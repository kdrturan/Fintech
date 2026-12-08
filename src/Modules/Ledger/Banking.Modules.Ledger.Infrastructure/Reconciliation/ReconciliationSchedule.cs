namespace Banking.Modules.Ledger.Infrastructure.Reconciliation;

/// <summary>Which day is due for reconciliation at a given moment. Kept apart from the loop so it can be checked alone.</summary>
public static class ReconciliationSchedule
{
    /// <summary>
    /// The day in <paramref name="zone"/> at <paramref name="now"/>, once its <paramref name="runAt"/> has come;
    /// before that, null: the day is not due yet, and the day before has had its turn.
    /// </summary>
    public static DateOnly? DueDate(DateTimeOffset now, TimeZoneInfo zone, TimeSpan runAt)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        return local.TimeOfDay >= runAt ? DateOnly.FromDateTime(local.DateTime) : null;
    }
}
