using System.Net;
using System.Text.Json;
using Banking.Messaging;
using Banking.Messaging.Inbox;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Audit.Infrastructure.Chain;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Modules.Transfers.Domain;
using Banking.Modules.Transfers.Infrastructure;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Banking.Modules.Transfers.Infrastructure.Recovery;
using Banking.SharedKernel;
using Banking.Web.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace Banking.IntegrationTests;

/// <summary>
/// The bank's own metrics (5.4), read the way an exporter would, from the meters of the host under test only:
/// <see cref="MetricCollector{T}"/> listens to the meters one host's factory made, so the hosts of other test classes,
/// running at the same time, do not add to the numbers.
/// </summary>
public sealed class MetricsTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private readonly BankingClient _ahmet = api.CreateBankingClient();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_completed_and_a_failed_transfer_are_counted_with_their_status()
    {
        using var settled = Meters.Collect<long>(api.Services, TransferMetrics.MeterName, TransferMetrics.Settled);
        var source = await _ahmet.OpenAccountWithAsync(100m);
        var destination = await _ahmet.OpenAccountAsync();

        using (var completed = await _ahmet.TransferAsync(source.Id, destination.Id, 30m))
        {
            completed.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        using (var refused = await _ahmet.TransferAsync(source.Id, destination.Id, 500m))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        }

        var measurements = settled.GetMeasurementSnapshot();
        measurements.Count.ShouldBe(2);
        measurements.ShouldAllBe(measurement => measurement.Value == 1);
        measurements[0].Tags[TransferMetrics.StatusTag].ShouldBe("completed");
        measurements[0].Tags.ShouldNotContainKey(TransferMetrics.ReasonTag);
        measurements[1].Tags[TransferMetrics.StatusTag].ShouldBe("failed");
        measurements[1].Tags[TransferMetrics.ReasonTag].ShouldBe("ledger.insufficient_funds");
    }

    [Fact]
    public async Task A_transfer_the_recovery_job_finishes_is_counted_when_its_commit_is_done()
    {
        using var settled = Meters.Collect<long>(api.Services, TransferMetrics.MeterName, TransferMetrics.Settled);
        var source = await _ahmet.OpenAccountWithAsync(100m);
        var destination = await _ahmet.OpenAccountAsync();

        // Recorded, never posted: the process died after step 1.
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TransfersDbContext>();
            var transfer = Transfer.Create(api.CustomerId, source.Id, destination.Id, Money.Of(25m, Currency.TRY)).Value;
            db.Transfers.Add(transfer);
            db.Entry(transfer).Property("CreatedAt").CurrentValue = DateTimeOffset.UtcNow - TimeSpan.FromHours(1);
            await db.SaveChangesAsync(Cancellation);
        }

        settled.GetMeasurementSnapshot().ShouldBeEmpty();

        await using (var scope = api.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<StuckTransferRecovery>().RunOnceAsync(Cancellation)).ShouldBe(1);
        }

        settled.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags[TransferMetrics.StatusTag].ShouldBe("completed");
    }

    [Fact]
    public async Task A_message_the_consumer_sets_aside_at_once_is_counted_with_the_reason()
    {
        var audit = api.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>();
        await audit.DeclareAsync(Cancellation);
        using var dead = Meters.Collect<long>(api.Services, MessagingMetrics.MeterName, MessagingMetrics.DeadLettered);

        await BrokerProbe.PublishAsync(api.RabbitMqConnectionString, api.Exchange, "tests.happened.v1", "{}", messageId: null);
        await BrokerProbe.PublishAsync(api.RabbitMqConnectionString, api.Exchange, "tests.happened.v1", "not json", Guid.CreateVersion7().ToString());
        while (await audit.ConsumeOnceAsync(Cancellation))
        {
        }

        var measurements = dead.GetMeasurementSnapshot();
        measurements.Count.ShouldBe(2);
        measurements.ShouldAllBe(measurement => (string?)measurement.Tags[MessagingMetrics.ConsumerTag] == "audit");
        measurements.Select(measurement => measurement.Tags[MessagingMetrics.ReasonTag]).ShouldBe(
            [MessagingMetrics.MissingMessageId, "UnreadableMessageException"],
            ignoreOrder: true);
    }

    [Fact]
    public async Task A_message_that_fails_on_every_delivery_is_counted_once_when_the_queue_sets_it_aside()
    {
        await using var host = api.WithWebHostBuilder(builder => builder.UseSetting("MessageConsumers:RetryDelay", "00:00:00.001"));
        var notifications = host.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
        await notifications.DeclareAsync(Cancellation);
        using var dead = Meters.Collect<long>(host.Services, MessagingMetrics.MeterName, MessagingMetrics.DeadLettered);

        // A credit the handler reads without trouble, but cannot store: its table is gone.
        var credit = new AccountCredited(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), api.CustomerId, 10m, "TRY");
        await BrokerProbe.PublishAsync(
            api.RabbitMqConnectionString,
            api.Exchange,
            AccountCredited.EventType,
            JsonSerializer.Serialize(credit, JsonSerializerOptions.Web),
            Guid.CreateVersion7().ToString());

        await NotificationsSqlAsync(host, "ALTER TABLE notifications.notifications RENAME TO notifications_gone");
        try
        {
            while (await notifications.ConsumeOnceAsync(Cancellation))
            {
            }
        }
        finally
        {
            await NotificationsSqlAsync(host, "ALTER TABLE notifications.notifications_gone RENAME TO notifications");
        }

        // Five deliveries, five failures, one message set aside.
        var measurement = dead.GetMeasurementSnapshot().ShouldHaveSingleItem();
        measurement.Tags[MessagingMetrics.ConsumerTag].ShouldBe("notifications");
        measurement.Tags[MessagingMetrics.ReasonTag].ShouldBe(MessagingMetrics.DeliveryLimit);
    }

    [Fact]
    public async Task The_audit_chain_reads_intact_until_a_record_is_slipped_in_past_the_application()
    {
        // Verification is off in this class's host: before any walk along the chain there is no value at all.
        using (var unknown = Meters.Collect<int>(api.Services, AuditMetrics.MeterName, AuditMetrics.ChainIntact))
        {
            unknown.RecordObservableInstruments();
            unknown.GetMeasurementSnapshot().ShouldBeEmpty();
        }

        await using var host = api.WithWebHostBuilder(builder => builder
            .UseSetting("AuditVerification:Enabled", "true")
            .UseSetting("AuditVerification:Interval", "00:00:00.1"));
        using var intact = Meters.Collect<int>(host.Services, AuditMetrics.MeterName, AuditMetrics.ChainIntact);

        // One record written the normal way, through the inbox: the chain has begun.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var message = new IncomingMessage(Guid.CreateVersion7(), "loyalty.points_earned.v1", """{"points":5}""", DateTimeOffset.UtcNow);
            (await scope.ServiceProvider.GetRequiredService<InboxProcessor<AuditDbContext>>().ProcessAsync(message, Cancellation)).ShouldBeTrue();
        }

        (await Meters.ObserveAsync(intact, value => value == 1)).ShouldBe(1);

        // INSERT is allowed (the triggers refuse only changes), but a record without a hash after the chain's start
        // breaks it. Before the start it would only be counted as older than the chain (4.7).
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database.ExecuteSqlAsync(
                $"INSERT INTO audit.records (message_id, event_type, payload) VALUES ({Guid.CreateVersion7()}, {"tests.slipped_in.v1"}, '{{}}')",
                Cancellation);
        }

        (await Meters.ObserveAsync(intact, value => value == 0)).ShouldBe(0);

        // A walk that cannot finish leaves no value: the last one, whatever it was, no longer says how the chain is.
        await AuditSqlAsync(host, "ALTER TABLE audit.records RENAME TO records_gone");
        try
        {
            await Meters.NoValueAsync(intact);
        }
        finally
        {
            await AuditSqlAsync(host, "ALTER TABLE audit.records_gone RENAME TO records");
        }
    }

    [Fact]
    public async Task The_bank_metrics_leave_over_otlp_with_the_others()
    {
        await using var receiver = await OtlpReceiver.StartAsync();
        await using var host = api.WithWebHostBuilder(builder => builder
            .UseSetting(BankingLogging.OtlpEndpointKey, receiver.Endpoint)
            .UseSetting("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf")
            .UseSetting("OTEL_METRIC_EXPORT_INTERVAL", "100"));
        using var http = host.CreateClient();
        using var teller = api.CreateTellerClient();
        var client = new BankingClient(http, teller);
        var source = await client.OpenAccountWithAsync(50m);
        var destination = await client.OpenAccountAsync();

        using (var completed = await client.TransferAsync(source.Id, destination.Id, 20m))
        {
            completed.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (receiver.Received.Any(item => item.Path == "/v1/metrics" && item.Body.Contains(TransferMetrics.Settled, StringComparison.Ordinal)))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
        }

        throw new ShouldAssertException($"{TransferMetrics.Settled} never arrived at /v1/metrics.");
    }

    private static async Task AuditSqlAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, string sql)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database.ExecuteSqlRawAsync(sql, Cancellation);
    }

    private static async Task NotificationsSqlAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, string sql)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Database.ExecuteSqlRawAsync(sql, Cancellation);
    }
}
