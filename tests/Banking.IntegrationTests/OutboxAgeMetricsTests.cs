using Banking.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace Banking.IntegrationTests;

/// <summary>
/// <see cref="MessagingMetrics.OldestWaitingAge"/> with the relays running (5.4). A class of its own, so its database and
/// its exchange are its own too: no events left unpublished by other tests, no other queues bound to the exchange.
/// </summary>
public sealed class OutboxAgeMetricsTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_oldest_waiting_event_ages_while_the_broker_refuses_and_is_gone_once_it_is_out()
    {
        await using var host = api.WithWebHostBuilder(builder => builder
            .UseSetting("OutboxRelay:Enabled", "true")
            .UseSetting("OutboxRelay:Interval", "00:00:00.1"));
        using var age = Meters.Collect<double>(host.Services, MessagingMetrics.MeterName, MessagingMetrics.OldestWaitingAge);
        using var http = host.CreateClient();

        // The relay has run and found nothing waiting.
        (await LedgerAgeAsync(age, seconds => seconds == 0)).ShouldBe(0);

        double waited;
        await using (await BrokerProbe.RefuseEverythingAsync(api.RabbitMqConnectionString, api.Exchange))
        {
            await new BankingClient(http, http).OpenAccountAsync();

            // AccountOpened cannot leave: the relay tries every 100 ms, and the event only gets older.
            var first = await LedgerAgeAsync(age, seconds => seconds > 0);
            waited = await LedgerAgeAsync(age, seconds => seconds > first + 0.3);

            // A newer event behind it does not make the wait look shorter: the age is the oldest one's.
            await new BankingClient(http, http).OpenAccountAsync();
            for (var reading = 0; reading < 5; reading++)
            {
                (await LedgerAgeAsync(age, _ => true)).ShouldBeGreaterThanOrEqualTo(waited);
                await Task.Delay(TimeSpan.FromMilliseconds(150), Cancellation);
            }
        }

        // The broker takes it again: the next round publishes it, and nothing waits.
        (await LedgerAgeAsync(age, seconds => seconds == 0)).ShouldBe(0);
        waited.ShouldBeGreaterThan(0.3);
    }

    private static Task<double> LedgerAgeAsync(MetricCollector<double> age, Func<double, bool> until) =>
        Meters.ObserveAsync(age, until, tags => (string?)tags[MessagingMetrics.ModuleTag] == "ledger");
}
