using System.Globalization;
using Banking.Modules.Ledger.Infrastructure.Reconciliation;

namespace Banking.IntegrationTests;

/// <summary>Which day is due at a given moment: Turkish days, from 02:00 (5.9). No database, only the calendar.</summary>
public sealed class ReconciliationScheduleTests
{
    private static readonly TimeZoneInfo Istanbul = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");

    [Theory]
    [InlineData("2026-12-07T22:59:59Z", null)] // 01:59:59 on the 8th in Istanbul: the 8th is not due yet
    [InlineData("2026-12-07T23:00:00Z", "2026-12-08")] // 02:00 on the 8th, while it is still the 7th in UTC
    [InlineData("2026-12-08T20:59:59Z", "2026-12-08")] // 23:59:59: still the 8th, for an application that was down at 02:00
    [InlineData("2026-12-08T21:00:00Z", null)] // midnight: the 9th, not due until its 02:00
    public void A_day_is_due_from_two_in_the_morning_turkish_time(string now, string? due)
    {
        var day = ReconciliationSchedule.DueDate(DateTimeOffset.Parse(now, CultureInfo.InvariantCulture), Istanbul, TimeSpan.FromHours(2));

        day.ShouldBe(due is null ? null : DateOnly.Parse(due, CultureInfo.InvariantCulture));
    }
}
