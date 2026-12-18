using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Transfers.Application;
using Banking.Modules.Transfers.Domain;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Transfers.Infrastructure.Recovery;

/// <summary>
/// Finishes transfers that a crash left in Pending (docs/adr/0003, docs/adr/0014): posts them to the Ledger again with the same
/// key, which either moves the money or returns the original result, then records the outcome.
/// Only Pending transfers are picked up; Completed and Failed are final and never retried.
/// Each transfer is finished in a transaction of its own (5.8): one that throws no longer rolls back the others of its
/// round. It counts a failed attempt instead, and after <see cref="TransferRecoveryOptions.MaxAttempts"/> it is set aside
/// for a person, so it stops taking a place in every round.
/// </summary>
public sealed partial class StuckTransferRecovery(
    TransfersDbContext db,
    ILedgerApi ledger,
    TransferMetrics metrics,
    IOptions<TransferRecoveryOptions> options,
    TimeProvider time,
    ILogger<StuckTransferRecovery> logger)
{
    private const int MaxErrorLength = 1000;

    private static readonly string Pending = nameof(TransferStatus.Pending);

    /// <returns>How many transfers were finished.</returns>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow() - options.Value.StuckAfter;
        var batchSize = options.Value.BatchSize;

        // Only candidates, without locks: each one is taken, and locked, in its own transaction below.
        var candidates = await db.Database
            .SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM transfers.transfers
                WHERE status = {Pending} AND created_at < {cutoff} AND recovery_set_aside_at IS NULL
                ORDER BY created_at
                LIMIT {batchSize}
                """)
            .ToListAsync(cancellationToken);

        var finished = 0;
        foreach (var id in candidates)
        {
            try
            {
                if (await FinishAsync(id, cancellationToken))
                {
                    finished++;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await RecordFailureAsync(id, exception, cancellationToken);
            }
        }

        metrics.WaitingForAPerson(await db.Transfers
            .FromSql($"SELECT * FROM transfers.transfers WHERE status = {Pending} AND recovery_set_aside_at IS NOT NULL")
            .CountAsync(cancellationToken));
        return finished;
    }

    /// <returns>False if the transfer was finished meanwhile, or another instance of this job holds it.</returns>
    private async Task<bool> FinishAsync(Guid id, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // FOR UPDATE: a request finishing the same transfer waits for us and then sees our outcome.
        // SKIP LOCKED: a second instance of this job goes on with the next transfer instead of waiting for this one.
        var locked = await db.Database
            .SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM transfers.transfers
                WHERE id = {id} AND status = {Pending}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return false;
        }

        var transfer = await db.Transfers.SingleAsync(candidate => candidate.Id == new TransferId(id), cancellationToken);
        var posted = await TransferSettlement.PostAsync(ledger, transfer, cancellationToken);
        TransferSettlement.Record(transfer, posted);

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // After the commit, not the save: a transaction rolled back after its save stored nothing.
        metrics.Stored(transfer);
        return true;
    }

    /// <summary>
    /// One more failed attempt, outside the transaction that failed. The error is the exception's type and message: the
    /// Ledger's own errors carry ids, not personal data.
    /// </summary>
    private async Task RecordFailureAsync(Guid id, Exception exception, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var error = $"{exception.GetType().Name}: {exception.Message}";
        if (error.Length > MaxErrorLength)
        {
            error = error[..MaxErrorLength];
        }

        var setAside = await db.Database
            .SqlQuery<bool>($"""
                UPDATE transfers.transfers
                SET recovery_attempts = recovery_attempts + 1,
                    recovery_error = {error},
                    recovery_set_aside_at = CASE WHEN recovery_attempts + 1 >= {options.Value.MaxAttempts} THEN {time.GetUtcNow()} END
                WHERE id = {id}
                RETURNING recovery_set_aside_at IS NOT NULL AS "Value"
                """)
            .ToListAsync(cancellationToken);

        if (setAside is [true])
        {
            LogSetAside(id, options.Value.MaxAttempts, exception);
        }
        else
        {
            LogAttemptFailed(id, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recovering transfer {TransferId} failed; it is tried again in the next round.")]
    private partial void LogAttemptFailed(Guid transferId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recovering transfer {TransferId} failed {Attempts} times; it is set aside for a person and the job goes on without it.")]
    private partial void LogSetAside(Guid transferId, int attempts, Exception exception);
}
