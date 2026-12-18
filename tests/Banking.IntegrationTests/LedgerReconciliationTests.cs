using System.Data.Common;
using System.Globalization;
using Banking.Modules.Ledger.Application.Abstractions;
using Banking.Modules.Ledger.Domain;
using Banking.Modules.Ledger.Infrastructure;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Ledger.Infrastructure.Reconciliation;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// The nightly ledger reconciliation (5.9) on a real database: what it finds when someone changes the ledger past the
/// application, that it corrects nothing, and that it runs once a day on one snapshot. Every test gets a database of its
/// own, because a test that breaks the ledger would break it for the next one. No API: the Ledger is driven directly.
/// </summary>
public sealed class LedgerReconciliationTests(PostgresFixture postgres) : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 8);

    // The test's database as the owner of the ledger's tables: what a person past the application could do.
    private string _owner = string.Empty;

    private string _app = string.Empty;

    // Every test's database has pools of its own; left open they would add up to the server's connection limit.
    private readonly HashSet<string> _connectionStrings = [];

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Books_that_agree_leave_a_run_with_no_differences()
    {
        await using var ledger = await NewLedgerAsync();
        var ahmet = await OpenAsync(ledger, 100m);
        var ayse = await OpenAsync(ledger, 50m);
        await TransferAsync(ledger, ahmet, ayse, 30m);

        var run = (await RunAsync(ledger, Today)).ShouldNotBeNull();

        run.DifferencesFound.ShouldBe(0);
        run.Differences.ShouldBeEmpty();
        run.AccountsChecked.ShouldBe(await CountAsync(ledger, "ledger.accounts"));
        run.EntriesChecked.ShouldBe(3);

        var stored = (await RunsAsync(ledger)).ShouldHaveSingleItem();
        stored.BusinessDate.ShouldBe(Today);
        stored.DifferencesFound.ShouldBe(0);
        stored.FinishedAt.ShouldBeGreaterThanOrEqualTo(stored.StartedAt);
    }

    [Fact]
    public async Task A_balance_changed_past_the_postings_is_found_and_left_as_it_is()
    {
        await using var ledger = await NewLedgerAsync();
        var ahmet = await OpenAsync(ledger, 100m);
        await AsOwnerAsync($"UPDATE ledger.accounts SET balance_amount = balance_amount + 10 WHERE id = '{ahmet}'");

        var run = (await RunAsync(ledger, Today)).ShouldNotBeNull();

        // The account, and the books of its currency: a customer's account grows with credits, so 10 more on it leaves
        // the debit side 10 short.
        run.Differences.Select(Shape).ShouldBe(
        [
            (DifferenceKind.BalanceMismatch, "TRY", ahmet, null, 100m, 110m),
            (DifferenceKind.BooksOutOfBalance, "TRY", null, null, 0m, -10m),
        ]);

        // Recorded with the run, and nothing corrected.
        (await RunsAsync(ledger)).ShouldHaveSingleItem().Differences.Select(Shape).ShouldBe(run.Differences.Select(Shape));
        (await BalanceAsync(ledger, ahmet)).ShouldBe(110m);
    }

    [Fact]
    public async Task A_posting_changed_afterwards_unbalances_its_entry_and_its_account()
    {
        await using var ledger = await NewLedgerAsync();
        var ahmet = await OpenAsync(ledger, 100m);
        var deposit = await ScalarAsync<Guid>(ledger, $"SELECT journal_entry_id FROM ledger.postings WHERE account_id = '{ahmet}'");
        await AsOwnerAsync($"UPDATE ledger.postings SET amount = 110 WHERE account_id = '{ahmet}'");

        var run = (await RunAsync(ledger, Today)).ShouldNotBeNull();

        // Each check sees its own side of it. The stored balances still agree with each other, so the books balance:
        // only the first two checks notice.
        run.Differences.Select(Shape).ShouldBe(
        [
            (DifferenceKind.UnbalancedEntry, "TRY", null, deposit, 0m, -10m),
            (DifferenceKind.BalanceMismatch, "TRY", ahmet, null, 110m, 100m),
        ]);
    }

    [Fact]
    public async Task Every_account_is_read_in_batches_and_none_is_missed()
    {
        // Batches of two: the run has to go on from where the previous batch ended.
        await using var ledger = await NewLedgerAsync(batchSize: 2);
        var accounts = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            accounts.Add(await OpenAsync(ledger, 10m));
        }

        await AsOwnerAsync($"UPDATE ledger.accounts SET balance_amount = 0 WHERE id = '{accounts[^1]}'");

        var run = (await RunAsync(ledger, Today)).ShouldNotBeNull();

        run.AccountsChecked.ShouldBe(await CountAsync(ledger, "ledger.accounts"));
        run.Differences.Where(difference => difference.Kind == DifferenceKind.BalanceMismatch)
            .ShouldHaveSingleItem().AccountId.ShouldBe(accounts[^1]);
    }

    [Fact]
    public async Task A_day_is_reconciled_once()
    {
        await using var ledger = await NewLedgerAsync();
        var ahmet = await OpenAsync(ledger, 100m);
        (await RunAsync(ledger, Today)).ShouldNotBeNull().DifferencesFound.ShouldBe(0);

        // Asked again the same day, as every instance asks every minute: done already, and the ledger is not read again.
        var read = false;
        await using (var again = Watching(onAccountsRead: () =>
        {
            read = true;
            return Task.CompletedTask;
        }))
        {
            (await RunAsync(again, Today)).ShouldBeNull();
        }

        read.ShouldBeFalse();

        // The next day is a run of its own, and the latest one is what counts.
        await AsOwnerAsync($"UPDATE ledger.accounts SET balance_amount = balance_amount + 1 WHERE id = '{ahmet}'");
        (await RunAsync(ledger, Today.AddDays(1))).ShouldNotBeNull().DifferencesFound.ShouldBe(2);

        (await RunsAsync(ledger)).Select(run => run.BusinessDate).ShouldBe([Today, Today.AddDays(1)], ignoreOrder: true);
        await using var scope = ledger.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<LedgerReconciliation>().LatestAsync(Cancellation))!.Differences.ShouldBe(2);
    }

    [Fact]
    public async Task While_one_instance_reconciles_another_leaves_the_day_to_it_at_once()
    {
        await using var ledger = await NewLedgerAsync();
        await OpenAsync(ledger, 100m);

        var read = false;
        await using var other = Watching(onAccountsRead: () =>
        {
            read = true;
            return Task.CompletedTask;
        });

        // The other instance looks while this one is in the middle of the day's run. Without the lock it would read the
        // whole ledger, then wait at the unique day for this run, which waits for it: so it gets five seconds, no more.
        var looked = false;
        ReconciliationRun? othersRun = null;
        await using var first = Watching(onAccountsRead: async () =>
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            patience.CancelAfter(TimeSpan.FromSeconds(5));
            othersRun = await RunAsync(other, Today, patience.Token);
            looked = true;
        });

        (await RunAsync(first, Today)).ShouldNotBeNull();

        looked.ShouldBeTrue();
        othersRun.ShouldBeNull();
        read.ShouldBeFalse();
    }

    [Fact]
    public async Task A_day_another_instance_finishes_just_as_this_one_takes_the_lock_is_left_to_it()
    {
        await using var ledger = await NewLedgerAsync();
        await OpenAsync(ledger, 100m);

        // The other instance commits the day's run and lets go of the lock right as this one takes it. This one must look
        // at the ledger as it is after that commit: from a snapshot taken before it, it would reconcile the day again.
        var day = Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var late = Ledger(1000, new AfterCommand("pg_try_advisory", () => AsOwnerAsync($"""
            INSERT INTO ledger.reconciliation_runs (id, business_date, started_at, finished_at, accounts_checked, entries_checked, differences_found)
            VALUES ('{Guid.CreateVersion7()}', '{day}', now(), now(), 1, 1, 0)
            """)));

        (await RunAsync(late, Today)).ShouldBeNull();
        (await RunsAsync(ledger)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task An_instance_lets_go_of_the_lock_when_its_run_ends()
    {
        await using var ledger = await NewLedgerAsync();
        await OpenAsync(ledger, 100m);

        // Held by a session, the lock would otherwise stay with the connection as it waits in the pool, and keep every
        // other instance from the next day's run. Npgsql's reset of a pooled connection would let go of it too, but that
        // reset can be turned off for speed: the run must not depend on it.
        await using var withoutReset = Ledger(1000, interceptor: null, connectionString: _app + ";No Reset On Close=true");
        (await RunAsync(withoutReset, Today)).ShouldNotBeNull();
        await using var connection = new NpgsqlConnection(_app);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(5009)", connection);
        (await command.ExecuteScalarAsync(Cancellation)).ShouldBe(true);
    }

    [Fact]
    public async Task Instances_at_the_same_time_reconcile_the_day_once()
    {
        await using var ledger = await NewLedgerAsync();
        await OpenAsync(ledger, 100m);

        // As several instances of the application would, each with its own connection and transaction.
        var runs = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => RunAsync(ledger, Today), Cancellation)));

        runs.Count(run => run is not null).ShouldBe(1);
        (await RunsAsync(ledger)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Money_that_moves_during_the_run_is_wholly_in_it_or_wholly_outside_it()
    {
        // One account a batch, and a deposit right after the first batch: the bank's TRY cash account, whose id comes
        // first, is read before the deposit, the customer's account after it.
        var deposited = false;
        await using var ledger = await NewLedgerAsync(batchSize: 1);
        var ahmet = await OpenAsync(ledger, 100m);
        await using var reconciling = Watching(batchSize: 1, onAccountsRead: async () =>
        {
            await DepositAsync(ledger, ahmet, 50m);
            deposited = true;
        });

        var run = (await RunAsync(reconciling, Today)).ShouldNotBeNull();

        // Read as it was before the deposit, everywhere. Read as it is at each moment, the cash would hold 100 and the
        // customer 150, and the books would be 50 out.
        deposited.ShouldBeTrue();
        run.Differences.ShouldBeEmpty();
        run.EntriesChecked.ShouldBe(1);
        (await BalanceAsync(ledger, ahmet)).ShouldBe(150m);

        // The next run sees the deposit, and still no difference.
        var next = (await RunAsync(ledger, Today.AddDays(1))).ShouldNotBeNull();
        next.Differences.ShouldBeEmpty();
        next.EntriesChecked.ShouldBe(2);
    }

    [Fact]
    public async Task The_application_may_add_runs_and_read_them_but_never_change_or_remove_them()
    {
        await using var ledger = await NewLedgerAsync();
        await OpenAsync(ledger, 100m);
        await AsOwnerAsync("UPDATE ledger.accounts SET balance_amount = balance_amount + 1 WHERE owner_id IS NOT NULL");
        (await RunAsync(ledger, Today)).ShouldNotBeNull().DifferencesFound.ShouldBe(2);

        await using var connection = new NpgsqlConnection(_app);
        await connection.OpenAsync(Cancellation);
        foreach (var sql in new[]
        {
            "UPDATE ledger.reconciliation_runs SET differences_found = 0",
            "DELETE FROM ledger.reconciliation_differences",
            "DELETE FROM ledger.reconciliation_runs",
            "TRUNCATE ledger.reconciliation_differences",
        })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            (await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Cancellation))).SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
        }

        (await RunsAsync(ledger)).ShouldHaveSingleItem().Differences.Count.ShouldBe(2);
    }

    public void Dispose()
    {
        foreach (var connectionString in _connectionStrings)
        {
            using var connection = new NpgsqlConnection(connectionString);
            NpgsqlConnection.ClearPool(connection);
        }
    }

    private static (DifferenceKind, string, Guid?, Guid?, decimal, decimal) Shape(ReconciliationDifference difference) =>
        (difference.Kind, difference.Currency, difference.AccountId, difference.JournalEntryId, difference.Expected, difference.Actual);

    private async Task<ServiceProvider> NewLedgerAsync(int batchSize = 1000)
    {
        var database = await postgres.CreateDatabaseAsync();
        _owner = database.Owner;
        _app = database.App;
        _connectionStrings.UnionWith([_owner, _app]);
        return Ledger(batchSize, interceptor: null);
    }

    /// <summary>
    /// Another instance on the same database, which does something of its own once, right after its reconciliation has
    /// read the first batch of accounts.
    /// </summary>
    private ServiceProvider Watching(Func<Task> onAccountsRead, int batchSize = 1000) =>
        Ledger(batchSize, new AfterCommand("FROM ledger.accounts WHERE id >", onAccountsRead));

    private ServiceProvider Ledger(int batchSize, AfterCommand? interceptor, string? connectionString = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Reconciliation:BatchSize"] = batchSize.ToString(CultureInfo.InvariantCulture),
            })
            .Build();

        var services = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddLedgerModule(connectionString ?? _app, configuration);
        _connectionStrings.Add(connectionString ?? _app);
        if (interceptor is not null)
        {
            services.ConfigureDbContext<LedgerDbContext>(options => options.AddInterceptors(interceptor));
        }

        return services.BuildServiceProvider();
    }

    private static async Task<ReconciliationRun?> RunAsync(ServiceProvider ledger, DateOnly day, CancellationToken? cancellation = null)
    {
        await using var scope = ledger.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LedgerReconciliation>().RunAsync(day, cancellation ?? Cancellation);
    }

    private static async Task<List<ReconciliationRun>> RunsAsync(ServiceProvider ledger)
    {
        await using var scope = ledger.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().ReconciliationRuns
            .AsNoTracking()
            .Include(run => run.Differences.OrderBy(difference => difference.Id))
            .ToListAsync(Cancellation);
    }

    /// <summary>Opens a TRY customer account and pays in <paramref name="deposit"/> from the bank's cash.</summary>
    private static async Task<Guid> OpenAsync(ServiceProvider ledger, decimal deposit)
    {
        var account = Account.OpenCustomerAccount(Guid.CreateVersion7(), Currency.TRY);
        await using (var scope = ledger.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAccountRepository>().AddAsync(account, Cancellation);
        }

        await DepositAsync(ledger, account.Id.Value, deposit);
        return account.Id.Value;
    }

    private static Task DepositAsync(ServiceProvider ledger, Guid account, decimal amount) =>
        PostAsync(ledger, new Posting(BankAccounts.Cash(Currency.TRY), Direction.Debit, Money.Of(amount, Currency.TRY)), new Posting(new AccountId(account), Direction.Credit, Money.Of(amount, Currency.TRY)));

    private static Task TransferAsync(ServiceProvider ledger, Guid from, Guid to, decimal amount) =>
        PostAsync(ledger, new Posting(new AccountId(from), Direction.Debit, Money.Of(amount, Currency.TRY)), new Posting(new AccountId(to), Direction.Credit, Money.Of(amount, Currency.TRY)));

    private static async Task PostAsync(ServiceProvider ledger, params Posting[] postings)
    {
        await using var scope = ledger.CreateAsyncScope();
        var posted = await scope.ServiceProvider.GetRequiredService<ILedgerPoster>().PostAsync(JournalEntry.Create(Guid.CreateVersion7(), postings), Cancellation);
        posted.IsSuccess.ShouldBeTrue();
    }

    private static async Task<decimal> BalanceAsync(ServiceProvider ledger, Guid account) =>
        (await ScalarAsync<decimal?>(ledger, $"SELECT balance_amount FROM ledger.accounts WHERE id = '{account}'")).ShouldNotBeNull();

    private static async Task<int> CountAsync(ServiceProvider ledger, string table) =>
        (int)await ScalarAsync<long>(ledger, $"SELECT count(*) FROM {table}");

    private static async Task<T> ScalarAsync<T>(ServiceProvider ledger, string sql)
    {
        await using var scope = ledger.CreateAsyncScope();
        var connection = scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database.GetDbConnection();
        await connection.OpenAsync(Cancellation);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)(await command.ExecuteScalarAsync(Cancellation))!;
    }

    private async Task AsOwnerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_owner);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Cancellation);
    }

    /// <summary>Runs something once, right after the reconciliation has run its first command containing <paramref name="text"/>.</summary>
    private sealed class AfterCommand(string text, Func<Task> action) : DbCommandInterceptor
    {
        private int _done;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(text, StringComparison.Ordinal) && Interlocked.Exchange(ref _done, 1) == 0)
            {
                await action();
            }

            return result;
        }
    }
}
