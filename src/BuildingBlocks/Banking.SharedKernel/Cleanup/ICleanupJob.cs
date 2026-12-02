namespace Banking.SharedKernel.Cleanup;

/// <summary>
/// Removes rows of one table that have outlived their use (faz-5-kararlar §8). Each module brings jobs for its own
/// tables only (docs/adr/0003); the runner in Banking.Web only decides when they run and how much they take at a time.
/// </summary>
public interface ICleanupJob
{
    /// <summary>What it cleans, for the logs, such as <c>ledger.outbox</c>.</summary>
    string Name { get; }

    /// <summary>
    /// Deletes at most <paramref name="batchSize"/> rows that are past their retention at <paramref name="now"/>, and
    /// returns how many. The runner calls it again while a batch comes back full: a few short deletes instead of one long
    /// one that would hold its locks for as long as it runs.
    /// </summary>
    Task<int> DeleteBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken);
}
