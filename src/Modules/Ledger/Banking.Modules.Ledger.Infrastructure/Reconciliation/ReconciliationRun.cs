namespace Banking.Modules.Ledger.Infrastructure.Reconciliation;

/// <summary>
/// One reconciliation of the ledger, at most one per day: what it read and what it found. Nothing it found is corrected;
/// the differences wait for a person. The application may add runs and read them, never change or remove them.
/// </summary>
public sealed class ReconciliationRun
{
    public ReconciliationRun(Guid id, DateOnly businessDate, DateTimeOffset startedAt, DateTimeOffset finishedAt, int accountsChecked, int entriesChecked, IReadOnlyList<ReconciliationDifference> differences)
    {
        ArgumentNullException.ThrowIfNull(differences);

        Id = id;
        BusinessDate = businessDate;
        StartedAt = startedAt;
        FinishedAt = finishedAt;
        AccountsChecked = accountsChecked;
        EntriesChecked = entriesChecked;
        DifferencesFound = differences.Count;
        Differences = [.. differences];
    }

    /// <summary>For EF Core, which sets the properties itself.</summary>
    private ReconciliationRun()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The day, in the configured time zone, this run belongs to. Unique: the guard against a second run.</summary>
    public DateOnly BusinessDate { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset FinishedAt { get; private set; }

    public int AccountsChecked { get; private set; }

    public int EntriesChecked { get; private set; }

    /// <summary>The number of <see cref="Differences"/>, kept on the run so the latest result is one row to read.</summary>
    public int DifferencesFound { get; private set; }

    public List<ReconciliationDifference> Differences { get; private set; } = [];
}

/// <summary>One thing that does not agree. <see cref="Expected"/> is what the postings say, <see cref="Actual"/> what was found.</summary>
public sealed record ReconciliationDifference(
    DifferenceKind Kind,
    string Currency,
    Guid? AccountId,
    Guid? JournalEntryId,
    decimal Expected,
    decimal Actual)
{
    /// <summary>A surrogate key for the database; a difference has no identity of its own.</summary>
    public long Id { get; private set; }
}

public enum DifferenceKind
{
    /// <summary>A journal entry whose debits and credits in a currency are not equal. Expected 0, actual debits minus credits.</summary>
    UnbalancedEntry,

    /// <summary>An account whose stored balance is not the sum of its postings. Expected the sum, actual the stored balance.</summary>
    BalanceMismatch,

    /// <summary>
    /// A currency whose stored balances do not balance: the accounts that grow with debits (assets, expenses) must hold
    /// as much as those that grow with credits (liabilities, income). Expected 0, actual the first minus the second.
    /// </summary>
    BooksOutOfBalance,
}

/// <summary>What the metrics tell about the latest run.</summary>
public sealed record LatestReconciliation(DateTimeOffset FinishedAt, int Differences);
