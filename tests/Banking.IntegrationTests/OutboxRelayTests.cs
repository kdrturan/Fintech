using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Banking.Messaging.Operations;
using Banking.Messaging.Outbox;
using Banking.Modules.Transfers.Contracts;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Banking.IntegrationTests;

/// <summary>
/// The relay (4.2): takes waiting messages from transfers.outbox, publishes them to the real broker with publisher
/// confirms, and marks the ones the broker confirmed. Tests of a class run one at a time; messages left by an earlier
/// test of the class are told apart by their ids.
/// </summary>
public sealed class OutboxRelayTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private readonly BankingClient _client = api.CreateBankingClient();

    [Fact]
    public async Task A_waiting_message_is_published_and_marked_once_the_broker_confirms_it()
    {
        await using var probe = await BrokerProbe.ListenAsync(api.RabbitMqConnectionString, api.Exchange);
        var transferId = (await CompleteTransfersAsync(1)).Single();
        var waiting = (await OutboxRowsAsync([transferId])).ShouldHaveSingleItem();
        waiting.PublishedAt.ShouldBeNull();

        await RunRelayAsync(api);

        var received = OnlyThese(await probe.DrainAsync(), [waiting.Id]).ShouldHaveSingleItem();
        received.RoutingKey.ShouldBe("transfers.transfer_completed.v1");
        received.BasicProperties.Type.ShouldBe("transfers.transfer_completed.v1");
        received.BasicProperties.ContentType.ShouldBe("application/json");
        received.BasicProperties.Persistent.ShouldBeTrue();
        Encoding.UTF8.GetString(received.Body.Span).ShouldBe(waiting.Payload);
        JsonSerializer.Deserialize<TransferCompleted>(received.Body.Span, JsonSerializerOptions.Web)!.TransferId.ShouldBe(transferId);

        (await OutboxRowsAsync([transferId])).ShouldHaveSingleItem().PublishedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_published_message_is_not_published_again()
    {
        await using var probe = await BrokerProbe.ListenAsync(api.RabbitMqConnectionString, api.Exchange);
        var transferId = (await CompleteTransfersAsync(1)).Single();
        var messageId = (await OutboxRowsAsync([transferId])).Single().Id;

        await RunRelayAsync(api);
        await RunRelayAsync(api);

        OnlyThese(await probe.DrainAsync(), [messageId]).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Messages_go_out_oldest_first()
    {
        await using var probe = await BrokerProbe.ListenAsync(api.RabbitMqConnectionString, api.Exchange);
        var transferIds = await CompleteTransfersAsync(5);
        var rows = await OutboxRowsAsync(transferIds);
        var inOrderOfTheTransfers = transferIds.Select(id => rows.Single(row => TransferIdOf(row) == id).Id).ToList();

        await RunRelayAsync(api);

        // Ids are UUIDv7 and grow with time: ORDER BY id is the order the transfers happened in.
        OnlyThese(await probe.DrainAsync(), inOrderOfTheTransfers).Select(MessageIdOf).ShouldBe(inOrderOfTheTransfers);
    }

    [Fact]
    public async Task A_message_another_relay_holds_is_skipped_not_waited_for()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var probe = await BrokerProbe.ListenAsync(api.RabbitMqConnectionString, api.Exchange);
        var transferIds = await CompleteTransfersAsync(2);
        var rows = await OutboxRowsAsync(transferIds);
        var (held, free) = (rows[0].Id, rows[1].Id);

        // Another instance of the application is publishing the first message right now: it holds the row's lock.
        await using (var other = api.Services.CreateAsyncScope())
        {
            var db = other.ServiceProvider.GetRequiredService<TransfersDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellation);
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM transfers.outbox WHERE id = {held} FOR UPDATE", cancellation);

            // Without SKIP LOCKED the relay would wait for that lock; give up long before the test does.
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            patience.CancelAfter(TimeSpan.FromSeconds(10));
            await RunRelayAsync(api, patience.Token);

            OnlyThese(await probe.DrainAsync(), [held, free]).Select(MessageIdOf).ShouldBe([free]);
        }

        // The other instance is gone without publishing (its transaction rolled back): the next round takes the row.
        await RunRelayAsync(api);
        OnlyThese(await probe.DrainAsync(), [held, free]).Select(MessageIdOf).ShouldBe([held]);
    }

    [Fact]
    public async Task While_the_broker_is_unreachable_messages_wait_in_the_outbox()
    {
        await using var probe = await BrokerProbe.ListenAsync(api.RabbitMqConnectionString, api.Exchange);
        var transferId = (await CompleteTransfersAsync(1)).Single();

        // Nothing listens on port 1: the connection is refused.
        await using (var offline = api.WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:RabbitMq", "amqp://banking:banking@127.0.0.1:1/")))
        {
            await Should.ThrowAsync<Exception>(() => RunRelayAsync(offline));
        }

        var waiting = (await OutboxRowsAsync([transferId])).ShouldHaveSingleItem();
        waiting.PublishedAt.ShouldBeNull();

        // The broker is back.
        await RunRelayAsync(api);
        OnlyThese(await probe.DrainAsync(), [waiting.Id]).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_message_the_broker_refuses_stays_in_the_outbox()
    {
        var transferId = (await CompleteTransfersAsync(1)).Single();

        // The broker answers with a nack. Without publisher confirms the relay would never hear it, mark the message
        // as published, and the message would be gone.
        await using (await BrokerProbe.RefuseEverythingAsync(api.RabbitMqConnectionString, api.Exchange))
        {
            await Should.ThrowAsync<Exception>(() => RunRelayAsync(api));
            (await OutboxRowsAsync([transferId])).ShouldHaveSingleItem().PublishedAt.ShouldBeNull();
        }

        // The refusing queue is gone. The message would wait five seconds for its next attempt (5.8); given back to the
        // relay, the next round delivers it.
        await OutboxRelease.ReleaseAsync(api.ConnectionString, "transfers", null, TestContext.Current.CancellationToken);
        await RunRelayAsync(api);
        (await OutboxRowsAsync([transferId])).ShouldHaveSingleItem().PublishedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_crash_after_the_broker_confirmed_publishes_the_message_again()
    {
        await using var probe = await BrokerProbe.ListenAsync(api.RabbitMqConnectionString, api.Exchange);
        var transferId = (await CompleteTransfersAsync(1)).Single();
        var messageId = (await OutboxRowsAsync([transferId])).Single().Id;

        // The broker confirms, then the process dies before the row is marked.
        await using (var crashing = WithPublisher(inner => new CrashAfterPublishing(inner)))
        {
            await Should.ThrowAsync<InvalidOperationException>(() => RunRelayAsync(crashing));
        }

        await RunRelayAsync(api);

        // At least once: the same message, with the same id, twice. A consumer must tell the second one apart (4.3).
        var received = OnlyThese(await probe.DrainAsync(), [messageId]);
        received.Count.ShouldBe(2);
        received.Select(MessageIdOf).Distinct().ShouldHaveSingleItem().ShouldBe(messageId);
        (await OutboxRowsAsync([transferId])).Single().PublishedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_round_that_fails_halfway_keeps_what_the_broker_already_confirmed()
    {
        await using var probe = await BrokerProbe.ListenAsync(api.RabbitMqConnectionString, api.Exchange);
        await RunRelayAsync(api);
        var transferIds = await CompleteTransfersAsync(2);
        var rows = await OutboxRowsAsync(transferIds);

        // The broker confirms the first message and refuses the second.
        await using (var failing = WithPublisher(inner => new FailOnSecond(inner)))
        {
            await Should.ThrowAsync<InvalidOperationException>(() => RunRelayAsync(failing));
        }

        var afterFailure = await OutboxRowsAsync(transferIds);
        afterFailure.Single(row => row.Id == rows[0].Id).PublishedAt.ShouldNotBeNull();
        afterFailure.Single(row => row.Id == rows[1].Id).PublishedAt.ShouldBeNull();

        await RunRelayAsync(api);

        // Each one exactly once: the confirmed first message was not rolled back and published again.
        OnlyThese(await probe.DrainAsync(), [rows[0].Id, rows[1].Id]).Select(MessageIdOf).ShouldBe([rows[0].Id, rows[1].Id]);
    }

    [Fact]
    public async Task A_message_that_no_queue_wants_is_kept_not_dropped()
    {
        // No probe bound to the exchange, and no consumers exist yet (4.3): nothing wants this message.
        await using var unrouted = await BrokerProbe.ReadUnroutedAsync(api.RabbitMqConnectionString, api.Exchange);
        var transferId = (await CompleteTransfersAsync(1)).Single();
        var messageId = (await OutboxRowsAsync([transferId])).Single().Id;

        await RunRelayAsync(api);

        OnlyThese(await unrouted.DrainAsync(), [messageId]).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task The_relay_keeps_its_channel_open_and_replaces_it_once_the_broker_closed_it()
    {
        // The first round opens the relay's channel and declares the exchange on it.
        var first = (await CompleteTransfersAsync(1)).Single();
        await RunRelayAsync(api);
        (await OutboxRowsAsync([first])).ShouldHaveSingleItem().PublishedAt.ShouldNotBeNull();

        // Someone deletes the exchange between two rounds. The channel is still open and is used again without declaring
        // anything, so the next message goes to an exchange that is gone, and the broker closes the channel.
        await BrokerProbe.DeleteExchangeAsync(api.RabbitMqConnectionString, api.Exchange);
        var second = (await CompleteTransfersAsync(1)).Single();

        var closed = await Should.ThrowAsync<AlreadyClosedException>(() => RunRelayAsync(api));
        closed.Message.ShouldContain("NOT_FOUND - no exchange");
        (await OutboxRowsAsync([second])).ShouldHaveSingleItem().PublishedAt.ShouldBeNull();

        // The next round finds the channel closed, opens a new one and declares the exchange again.
        await RunRelayAsync(api);
        (await OutboxRowsAsync([second])).ShouldHaveSingleItem().PublishedAt.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("OutboxRelay:BatchSize", "0")]
    [InlineData("OutboxRelay:Interval", "00:00:00")]
    [InlineData("ConnectionStrings:RabbitMq", "localhost:5672")]
    [InlineData("MessageConsumers:Prefetch", "0")]
    [InlineData("MessageConsumers:RetryInterval", "00:00:00")]
    [InlineData("MessageConsumers:RetryDelay", "00:02:00")]
    public void Wrong_messaging_settings_stop_the_application_from_starting(string key, string value)
    {
        using var misconfigured = api.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        Should.Throw<Exception>(() => misconfigured.Services).Message.ShouldContain(key);
    }

    private static IReadOnlyList<BasicGetResult> OnlyThese(List<BasicGetResult> received, IReadOnlyCollection<Guid> messageIds) =>
        [.. received.Where(message => messageIds.Contains(MessageIdOf(message)))];

    private static Guid MessageIdOf(BasicGetResult message) => Guid.Parse(message.BasicProperties.MessageId!);

    private static Guid TransferIdOf(OutboxMessage row) =>
        JsonDocument.Parse(row.Payload).RootElement.GetProperty("transferId").GetGuid();

    private static async Task RunRelayAsync(WebApplicationFactory<Program> host, CancellationToken? cancellation = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var relay = scope.ServiceProvider.GetRequiredService<OutboxRelay<TransfersDbContext>>();
        await relay.RunOnceAsync(cancellation ?? TestContext.Current.CancellationToken);
    }

    /// <summary>The same API and database, with the broker publisher wrapped in a test double.</summary>
    private WebApplicationFactory<Program> WithPublisher(Func<IOutboxPublisher<TransfersDbContext>, IOutboxPublisher<TransfersDbContext>> wrap) =>
        api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var original = services.Single(descriptor => descriptor.ServiceType == typeof(IOutboxPublisher<TransfersDbContext>));
            var implementation = original.ImplementationType!;
            services.Remove(original);
            services.Add(new ServiceDescriptor(implementation, implementation, original.Lifetime));
            services.Add(new ServiceDescriptor(
                typeof(IOutboxPublisher<TransfersDbContext>),
                provider => wrap((IOutboxPublisher<TransfersDbContext>)provider.GetRequiredService(implementation)),
                original.Lifetime));
        }));

    /// <summary>Completed transfers, one after another, each leaving one waiting message.</summary>
    private async Task<List<Guid>> CompleteTransfersAsync(int count)
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var ids = new List<Guid>();

        for (var i = 0; i < count; i++)
        {
            using var response = await _client.TransferAsync(ahmet.Id, ayse.Id, 1m);
            response.StatusCode.ShouldBe(HttpStatusCode.Created);
            ids.Add((await response.Content.ReadFromJsonAsync<TransferDto>(TestContext.Current.CancellationToken))!.Id);
        }

        return ids;
    }

    /// <summary>The outbox rows about these transfers, oldest first.</summary>
    private async Task<List<OutboxMessage>> OutboxRowsAsync(IReadOnlyCollection<Guid> transferIds)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TransfersDbContext>();
        var all = await db.Outbox.AsNoTracking().OrderBy(row => row.Id).ToListAsync(TestContext.Current.CancellationToken);
        return [.. all.Where(row => transferIds.Contains(TransferIdOf(row)))];
    }

    private sealed class CrashAfterPublishing(IOutboxPublisher<TransfersDbContext> inner) : IOutboxPublisher<TransfersDbContext>
    {
        public async Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken)
        {
            await inner.PublishAsync(message, cancellationToken);
            throw new InvalidOperationException("Simulated crash after the broker confirmed the message.");
        }
    }

    private sealed class FailOnSecond(IOutboxPublisher<TransfersDbContext> inner) : IOutboxPublisher<TransfersDbContext>
    {
        private int _calls;

        public Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken) =>
            ++_calls == 2
                ? throw new InvalidOperationException("Simulated refusal of the second message.")
                : inner.PublishAsync(message, cancellationToken);
    }
}
