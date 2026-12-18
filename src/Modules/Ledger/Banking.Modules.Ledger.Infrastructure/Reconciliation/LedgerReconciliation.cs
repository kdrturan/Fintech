using System.Data;
using Banking.Modules.Ledger.Domain;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Ledger.Infrastructure.Reconciliation;

/// <summary>
/// Checks that the ledger agrees with itself (faz-5-kararlar §6), and records what does not. It never corrects anything:
/// a correction would remove the mistake and its trace together, so a person looks at every difference.
/// <list type="number">
/// <item>Every journal entry is balanced: its debits equal its credits, per currency.</item>
/// <item>Every account's stored balance is the sum of its postings, the source of truth (ADR 0009).</item>
/// <item>The books balance, per currency: what the debit accounts hold equals what the credit accounts hold.</item>
/// </list>
/// The whole run reads one snapshot, in a REPEATABLE READ transaction: money that moves while it reads is either
/// wholly in what it sees or wholly outside it, and nothing waits for it.
/// </summary>
public sealed class LedgerReconciliation(LedgerDbContext db, TimeProvider time, IOptions<ReconciliationOptions> options)
{
    /// <summary>
    /// The application's own number for this job's PostgreSQL advisory lock. Every instance uses the same one, so only one
    /// of them reconciles at a time; the others find it taken and leave it.
    /// </summary>
    private const long LockKey = 5_009;

    /// <summary>
    /// Reconciles the ledger for <paramref name="businessDate"/>, unless that day was already reconciled or another instance
    /// is doing it now: then null.
    /// </summary>
    public async Task<ReconciliationRun?> RunAsync(DateOnly businessDate, CancellationToken cancellationToken)
    {
        // The lock is taken before the transaction, on the connection the transaction then uses. Inside it, the statement
        // that took the lock would also fix the snapshot: should another instance commit the day and let go of the lock
        // between the two, this one would get the lock yet not see that commit, and reconcile the day again.
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var locked = await db.Database.SqlQuery<bool>($"""SELECT pg_try_advisory_lock({LockKey}) AS "Value" """).SingleAsync(cancellationToken);
            if (!locked)
            {
                return null;
            }

            try
            {
                return await ReconcileAsync(businessDate, cancellationToken);
            }
            finally
            {
                // Held by the session, so let go of it here. Should this fail, the connection is broken and the server let go
                // of it already, or the pool resets the connection (DISCARD ALL) before anyone uses it again.
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({LockKey})", CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>When the latest run finished and how many differences it found; null before the first run.</summary>
    public async Task<LatestReconciliation?> LatestAsync(CancellationToken cancellationToken) =>
        await db.ReconciliationRuns
            .AsNoTracking()
            .OrderByDescending(run => run.BusinessDate)
            .Select(run => new LatestReconciliation(run.FinishedAt, run.DifferencesFound))
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<ReconciliationRun?> ReconcileAsync(DateOnly businessDate, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);

        // The first statement fixes the snapshot, after the lock: a run another instance committed before letting go of it
        // is in it. The day already done: nothing else is read, so instances that look every minute cost next to nothing.
        if (await db.ReconciliationRuns.AnyAsync(run => run.BusinessDate == businessDate, cancellationToken))
        {
            return null;
        }

        var startedAt = time.GetUtcNow();
        var entries = await db.JournalEntries.CountAsync(cancellationToken);
        var differences = await UnbalancedEntriesAsync(cancellationToken);
        var (accounts, books) = await CheckAccountsAsync(differences, cancellationToken);

        differences.AddRange(books
            .Where(currency => currency.Value != 0m)
            .OrderBy(currency => currency.Key, StringComparer.Ordinal)
            .Select(currency => new ReconciliationDifference(DifferenceKind.BooksOutOfBalance, currency.Key, null, null, 0m, currency.Value)));

        var run = new ReconciliationRun(Guid.CreateVersion7(), businessDate, startedAt, time.GetUtcNow(), accounts, entries, differences);
        db.ReconciliationRuns.Add(run);

        // The unique day stays the last guard, for whatever writes a run without the lock.
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return run;
    }

    private async Task<List<ReconciliationDifference>> UnbalancedEntriesAsync(CancellationToken cancellationToken)
    {
        // Only the entries that do not balance come back, so the answer stays small however large the ledger is.
        var unbalanced = await db.Database.SqlQuery<EntryNet>($"""
            SELECT journal_entry_id, currency, SUM(CASE WHEN direction = 'Debit' THEN amount ELSE -amount END) AS net
            FROM ledger.postings
            GROUP BY journal_entry_id, currency
            HAVING SUM(CASE WHEN direction = 'Debit' THEN amount ELSE -amount END) <> 0
            ORDER BY journal_entry_id, currency
            """).ToListAsync(cancellationToken);

        return [.. unbalanced.Select(entry =>
            new ReconciliationDifference(DifferenceKind.UnbalancedEntry, entry.Currency.Trim(), null, entry.JournalEntryId, 0m, entry.Net))];
    }

    /// <summary>
    /// Compares each account's stored balance with its postings, in batches in the order of the ids, and adds up the
    /// books per currency on the way.
    /// </summary>
    private async Task<(int Accounts, Dictionary<string, decimal> Books)> CheckAccountsAsync(
        List<ReconciliationDifference> differences,
        CancellationToken cancellationToken)
    {
        var books = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var checkedAccounts = 0;
        var after = Guid.Empty;

        while (true)
        {
            var batch = await db.Accounts
                .FromSql($"SELECT * FROM ledger.accounts WHERE id > {after} ORDER BY id LIMIT {options.Value.BatchSize}")
                .AsNoTracking()
                .ToListAsync(cancellationToken);

            if (batch.Count == 0)
            {
                return (checkedAccounts, books);
            }

            var ids = batch.Select(account => account.Id.Value).ToArray();
            var totals = await db.Database.SqlQuery<PostingTotals>($"""
                SELECT account_id,
                       COALESCE(SUM(amount) FILTER (WHERE direction = 'Debit'), 0) AS debits,
                       COALESCE(SUM(amount) FILTER (WHERE direction = 'Credit'), 0) AS credits
                FROM ledger.postings
                WHERE account_id = ANY({ids})
                GROUP BY account_id
                """).ToDictionaryAsync(total => total.AccountId, cancellationToken);

            foreach (var account in batch)
            {
                // The domain decides which side makes an account grow (Account.EffectOf): asked once, for one unit.
                var debitSign = account.EffectOf(Direction.Debit, Money.Of(1m, account.Currency)).Amount;
                var posted = totals.TryGetValue(account.Id.Value, out var total) ? debitSign * (total.Debits - total.Credits) : 0m;
                var stored = account.Balance.Amount;

                if (posted != stored)
                {
                    differences.Add(new ReconciliationDifference(DifferenceKind.BalanceMismatch, account.Currency.Code, account.Id.Value, null, posted, stored));
                }

                books[account.Currency.Code] = books.GetValueOrDefault(account.Currency.Code) + (debitSign * stored);
            }

            checkedAccounts += batch.Count;
            after = batch[^1].Id.Value;
        }
    }

    private sealed record EntryNet(Guid JournalEntryId, string Currency, decimal Net);

    private sealed record PostingTotals(Guid AccountId, decimal Debits, decimal Credits);
}
