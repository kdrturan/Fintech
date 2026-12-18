using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Ledger.Infrastructure.Reconciliation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Events;

namespace Banking.IntegrationTests;

/// <summary>
/// The reconciliation as the application runs it (5.9): on its own, once a day, with a Critical log and a metric when
/// it finds a difference. The class has one database, and the one test that writes to it breaks the ledger on purpose.
/// </summary>
public sealed class ReconciliationServiceTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_difference_is_a_critical_log_and_a_metric_that_every_instance_shows()
    {
        var account = await api.OpenAccountWithAsync(100m);
        await api.AsOwnerAsync($"UPDATE ledger.accounts SET balance_amount = balance_amount + 1 WHERE id = '{account}'");

        // The loop is off in this class's host: before any run there is no value at all.
        using (var unknown = Meters.Collect<int>(api.Services, ReconciliationMetrics.MeterName, ReconciliationMetrics.Differences))
        {
            unknown.RecordObservableInstruments();
            unknown.GetMeasurementSnapshot().ShouldBeEmpty();
        }

        // Due from midnight, so the day's run is due whenever the test runs.
        var logs = new CapturedLogs();
        await using var host = Reconciling(logs);
        using var differences = Meters.Collect<int>(host.Services, ReconciliationMetrics.MeterName, ReconciliationMetrics.Differences);

        (await Meters.ObserveAsync(differences, count => count > 0)).ShouldBe(2);
        var critical = logs.Events.Where(logEvent => logEvent.Level == LogEventLevel.Fatal).ShouldHaveSingleItem();
        critical.MessageTemplate.Text.ShouldStartWith("Ledger reconciliation of {BusinessDate} found {Differences} difference(s)");

        // Another instance, or this one after a restart: the same number, from the database, and no second run.
        var otherLogs = new CapturedLogs();
        await using var other = Reconciling(otherLogs);
        using var otherDifferences = Meters.Collect<int>(other.Services, ReconciliationMetrics.MeterName, ReconciliationMetrics.Differences);
        (await Meters.ObserveAsync(otherDifferences, count => count > 0)).ShouldBe(2);
        using var lastRun = Meters.Collect<long>(other.Services, ReconciliationMetrics.MeterName, ReconciliationMetrics.LastRun);
        var finished = await Meters.ObserveAsync(lastRun, _ => true);
        otherLogs.Events.ShouldNotContain(logEvent => logEvent.Level == LogEventLevel.Fatal);

        await using var scope = api.Services.CreateAsyncScope();
        var run = await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().ReconciliationRuns.AsNoTracking().SingleAsync(Cancellation);
        var istanbul = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
        finished.ShouldBe(run.FinishedAt.ToUnixTimeSeconds());
        run.BusinessDate.ShouldBe(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(run.StartedAt, istanbul).DateTime));
    }

    [Theory]
    [InlineData("Reconciliation:TimeZone", "Mars/Olympus_Mons")]
    [InlineData("Reconciliation:RunAt", "1.00:00:00")]
    [InlineData("Reconciliation:Interval", "00:00:00")]
    [InlineData("Reconciliation:BatchSize", "0")]
    public void Wrong_settings_stop_the_application_from_starting(string key, string value)
    {
        using var misconfigured = api.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        Should.Throw<Exception>(() => misconfigured.Services).Message.ShouldContain(key);
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Reconciling(CapturedLogs logs) =>
        api.WithWebHostBuilder(builder =>
        {
            logs.Install(builder);
            builder.UseSetting("Reconciliation:Enabled", "true");
            builder.UseSetting("Reconciliation:RunAt", "00:00:00");
            builder.UseSetting("Reconciliation:Interval", "00:00:00.1");
        });
}
