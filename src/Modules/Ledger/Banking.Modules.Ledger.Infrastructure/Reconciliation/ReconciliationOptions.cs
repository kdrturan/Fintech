namespace Banking.Modules.Ledger.Infrastructure.Reconciliation;

/// <summary>When the ledger is reconciled (faz-5-kararlar §6): once a day, at night, Turkish time.</summary>
public sealed class ReconciliationOptions
{
    public const string SectionName = "Reconciliation";

    public const int MaxBatchSize = 10_000;

    /// <summary>Tests switch the background loop off and run <see cref="LedgerReconciliation"/> themselves.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The time zone whose days are reconciled, as an IANA id. Turkey has been UTC+3 all year since 2016.</summary>
    public string TimeZone { get; set; } = "Europe/Istanbul";

    /// <summary>
    /// From what time of the day, in <see cref="TimeZone"/>, the day's run is due. An application that is down then runs
    /// it when it is back, the same day; a day it missed altogether is not run afterwards, since every run reads the
    /// ledger as it is at that moment.
    /// </summary>
    public TimeSpan RunAt { get; set; } = TimeSpan.FromHours(2);

    /// <summary>How often each instance looks whether the day's run is due and still to do.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Accounts read at a time, so a large ledger never has to fit in memory at once.</summary>
    public int BatchSize { get; set; } = 1000;

    /// <summary>The zone <see cref="TimeZone"/> names; null if this machine does not know it.</summary>
    public TimeZoneInfo? Zone() =>
        TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out var zone) ? zone : null;
}
