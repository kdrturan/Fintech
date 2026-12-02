using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Banking.Messaging;
using Banking.Messaging.Inbox;
using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Transfers.Contracts;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;

namespace Banking.IntegrationTests;

/// <summary>
/// The consumer side (4.3), with a probe consumer standing in for the modules to come: the inbox, acknowledging only
/// after the commit, sending failures back, and the dead letter queue. Tests take messages one at a time
/// (<see cref="RabbitMqConsumer{TContext}.ConsumeOnceAsync"/>); one test runs the real subscription.
/// </summary>
public sealed class MessageConsumerTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>, IAsyncLifetime
{
    private readonly BankingClient _client = api.CreateBankingClient();

    private WebApplicationFactory<Program> _host = null!;

    private string Queue => RabbitMqTopology.QueueName(api.Exchange, ConsumerProbeDbContext.ConsumerName);

    private string DeadLetterQueue => RabbitMqTopology.DeadLetterQueueName(Queue);

    private ProbeBehavior Behavior => _host.Services.GetRequiredService<ProbeBehavior>();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = WithProbeConsumer(subscribed: false);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ConsumerProbeDbContext>();
            var exists = await db.Database
                .SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = {ConsumerProbeDbContext.Schema}) AS \"Value\"")
                .SingleAsync(Cancellation);
            if (!exists)
            {
                // As the owner, as a migration would: the application role may not create a schema. The default
                // privileges of db/init give its rows to the application.
                await api.AsOwnerAsync(db.Database.GenerateCreateScript());
            }
        }

        // From here on, every transfer event is kept for the probe. Tests of the class share the queues: start empty.
        await _host.Services.GetRequiredService<RabbitMqConsumer<ConsumerProbeDbContext>>().DeclareAsync(Cancellation);
        await BrokerProbe.PurgeAsync(api.RabbitMqConnectionString, api.Exchange, Queue, DeadLetterQueue);
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task A_published_event_is_handled_once_and_acknowledged()
    {
        var transferId = await CompleteTransferAsync();
        await RunRelayAsync();

        (await ConsumeAsync()).ShouldBeTrue();

        var handled = (await HandledAsync()).Where(row => row.TransferId == transferId).ShouldHaveSingleItem();
        handled.Type.ShouldBe(TransferCompleted.EventType);
        var inbox = (await InboxAsync(handled.MessageId)).ShouldHaveSingleItem();
        inbox.Consumer.ShouldBe(ConsumerProbeDbContext.ConsumerName);
        inbox.Type.ShouldBe(TransferCompleted.EventType);

        // Acknowledged: nothing comes back.
        (await ConsumeAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_second_delivery_of_the_same_message_changes_nothing()
    {
        // At least once: the relay can publish a message twice (OutboxRelayTests, crash after the confirm).
        var (id, body) = NewMessage();
        await PublishAsync(body, id);
        await PublishAsync(body, id);

        (await ConsumeAsync()).ShouldBeTrue();
        (await ConsumeAsync()).ShouldBeTrue();

        (await HandledAsync()).Count(row => row.MessageId == id).ShouldBe(1);
        Behavior.Deliveries.Count(delivery => delivery == id).ShouldBe(1);   // the second never reached the handler
        (await InboxAsync(id)).ShouldHaveSingleItem();
        (await ConsumeAsync()).ShouldBeFalse();   // both acknowledged
    }

    [Fact]
    public async Task Two_deliveries_of_the_same_message_at_the_same_moment_are_handled_once()
    {
        // Two instances of the application each got a copy and handle it in parallel.
        var (id, body) = NewMessage();
        var message = new IncomingMessage(id, TransferCompleted.EventType, body);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Behavior.BeforeHandling = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };

        // The first has written its inbox row and is handling the message; its transaction is still open.
        var first = ProcessAsync(message);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);

        // The second waits on the first one's inbox row instead of handling the message as well.
        var second = ProcessAsync(message);
        await WaitUntilAQueryWaitsForALockAsync();
        release.SetResult();

        (await Task.WhenAll(first, second)).ShouldBe([true, false]);
        (await HandledAsync()).Count(row => row.MessageId == id).ShouldBe(1);
        Behavior.Deliveries.Count(delivery => delivery == id).ShouldBe(1);
    }

    [Fact]
    public async Task A_failed_attempt_leaves_nothing_behind_and_the_message_comes_back()
    {
        var (id, body) = NewMessage();
        await PublishAsync(body, id);
        Behavior.FailNext(1);

        (await ConsumeAsync()).ShouldBeTrue();
        (await HandledAsync()).ShouldNotContain(row => row.MessageId == id);
        (await InboxAsync(id)).ShouldBeEmpty();   // rolled back with the rest

        (await ConsumeAsync()).ShouldBeTrue();
        (await HandledAsync()).Count(row => row.MessageId == id).ShouldBe(1);
        Behavior.Deliveries.Count(delivery => delivery == id).ShouldBe(2);
        (await ConsumeAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_failed_message_waits_before_it_goes_back_and_waits_longer_each_time()
    {
        var retryDelay = TimeSpan.FromMilliseconds(300);
        await using var patient = WithProbeConsumer(subscribed: false, retryDelay);
        var consumer = patient.Services.GetRequiredService<RabbitMqConsumer<ConsumerProbeDbContext>>();
        var (id, body) = NewMessage();
        await PublishAsync(body, id);
        patient.Services.GetRequiredService<ProbeBehavior>().FailNext(2);

        // Lower bounds only: a wait is never shorter than asked for, but the machine may add to it.
        var first = Stopwatch.StartNew();
        (await consumer.ConsumeOnceAsync(Cancellation)).ShouldBeTrue();
        first.Elapsed.ShouldBeGreaterThanOrEqualTo(retryDelay);

        var second = Stopwatch.StartNew();
        (await consumer.ConsumeOnceAsync(Cancellation)).ShouldBeTrue();
        second.Elapsed.ShouldBeGreaterThanOrEqualTo(retryDelay * 2);

        (await consumer.ConsumeOnceAsync(Cancellation)).ShouldBeTrue();
        (await HandledAsync()).Count(row => row.MessageId == id).ShouldBe(1);
    }

    [Fact]
    public async Task A_message_whose_change_cannot_be_stored_is_not_acknowledged()
    {
        // The handler succeeds, but the commit fails: a row with the message's key is already there.
        var (id, body) = NewMessage();
        await InsertHandledAsync(id);
        await PublishAsync(body, id);

        (await ConsumeAsync()).ShouldBeTrue();
        (await InboxAsync(id)).ShouldBeEmpty();

        // Acknowledged before the commit, the message would be gone now. It is still in the queue.
        await DeleteHandledAsync(id);
        (await ConsumeAsync()).ShouldBeTrue();
        (await HandledAsync()).Single(row => row.MessageId == id).TransferId.ShouldNotBe(Guid.Empty);
        (await ConsumeAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_message_that_always_fails_is_dead_lettered_and_the_queue_moves_on()
    {
        var (hopeless, hopelessBody) = NewMessage();
        var (fine, fineBody) = NewMessage();
        Behavior.AlwaysFail(hopeless);
        await PublishAsync(hopelessBody, hopeless);
        await PublishAsync(fineBody, fine);

        var takes = 0;
        while (await ConsumeAsync())
        {
            (++takes).ShouldBeLessThan(50);
        }

        Behavior.Deliveries.Count(delivery => delivery == hopeless).ShouldBe(RabbitMqTopology.MaxDeliveries);
        (await HandledAsync()).Count(row => row.MessageId == fine).ShouldBe(1);   // not stuck behind the hopeless one

        var dead = OnlyThese(await DeadLettersAsync(hopeless), hopeless).ShouldHaveSingleItem();
        Header(dead, "x-first-death-reason").ShouldBe("delivery_limit");
        Encoding.UTF8.GetString(dead.Body.Span).ShouldBe(hopelessBody);
    }

    [Fact]
    public async Task An_unreadable_message_goes_to_the_dead_letter_queue_at_once()
    {
        var id = Guid.CreateVersion7();
        await PublishAsync("{ this is not a transfer", id);

        (await ConsumeAsync()).ShouldBeTrue();
        (await ConsumeAsync()).ShouldBeFalse();

        Behavior.Deliveries.Count(delivery => delivery == id).ShouldBe(1);   // not tried again
        (await InboxAsync(id)).ShouldBeEmpty();
        Header(OnlyThese(await DeadLettersAsync(id), id).ShouldHaveSingleItem(), "x-first-death-reason").ShouldBe("rejected");
    }

    [Fact]
    public async Task A_message_without_an_id_is_never_handled()
    {
        // Without an id a second delivery could not be recognised.
        var (_, body) = NewMessage();
        await PublishAsync(body, messageId: null);

        (await ConsumeAsync()).ShouldBeTrue();
        (await ConsumeAsync()).ShouldBeFalse();

        Behavior.Deliveries.ShouldBeEmpty();
        var dead = (await DeadLettersAsync(message => message.BasicProperties.MessageId is null)).ShouldHaveSingleItem();
        dead.BasicProperties.MessageId.ShouldBeNull();
        Header(dead, "x-first-death-reason").ShouldBe("rejected");
    }

    [Fact]
    public async Task The_subscription_handles_messages_as_they_arrive()
    {
        await using var subscribed = WithProbeConsumer(subscribed: true);
        _ = subscribed.Services;   // starts the host, and with it the subscription

        var transferId = await CompleteTransferAsync();
        await RunRelayAsync();

        // No Task.Delay guess: poll until the subscription has handled it, and give up long before the test does.
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(10));
        while (!(await HandledAsync()).Any(row => row.TransferId == transferId))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), patience.Token);
        }
    }

    private WebApplicationFactory<Program> WithProbeConsumer(bool subscribed, TimeSpan? retryDelay = null) =>
        api.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("MessageConsumers:Enabled", subscribed ? "true" : "false");

            // A failed message waits before it goes back (1 second by default, doubling); tests need no more than a blink.
            builder.UseSetting("MessageConsumers:RetryDelay", (retryDelay ?? TimeSpan.FromMilliseconds(1)).ToString("c", CultureInfo.InvariantCulture));
            builder.ConfigureTestServices(services =>
            {
                services.AddDbContext<ConsumerProbeDbContext>(options => options
                    .UseNpgsql(api.ConnectionString)
                    .UseSnakeCaseNamingConvention());
                services.AddSingleton<ProbeBehavior>();
                services.AddMessageConsumer<ConsumerProbeDbContext, ProbeHandler>(ConsumerProbeDbContext.ConsumerName, "transfers.#");
            });
        });

    private Task<bool> ConsumeAsync() =>
        _host.Services.GetRequiredService<RabbitMqConsumer<ConsumerProbeDbContext>>().ConsumeOnceAsync(Cancellation);

    private async Task<bool> ProcessAsync(IncomingMessage message)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<InboxProcessor<ConsumerProbeDbContext>>().ProcessAsync(message, Cancellation);
    }

    private async Task RunRelayAsync()
    {
        await using var scope = api.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxRelay<TransfersDbContext>>().RunOnceAsync(Cancellation);
    }

    private Task PublishAsync(string body, Guid? messageId) =>
        BrokerProbe.PublishAsync(api.RabbitMqConnectionString, api.Exchange, TransferCompleted.EventType, body, messageId?.ToString());

    private async Task<Guid> CompleteTransferAsync()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        using var response = await _client.TransferAsync(ahmet.Id, ayse.Id, 1m);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<TransferDto>(Cancellation))!.Id;
    }

    /// <summary>A transfer event as the Transfers relay would publish it, under a new id.</summary>
    private static (Guid Id, string Body) NewMessage()
    {
        var completed = new TransferCompleted(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 1m, "TRY");
        return (Guid.CreateVersion7(), JsonSerializer.Serialize(completed, JsonSerializerOptions.Web));
    }

    private async Task<List<HandledEvent>> HandledAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ConsumerProbeDbContext>().Handled.AsNoTracking().ToListAsync(Cancellation);
    }

    private async Task<List<InboxMessage>> InboxAsync(Guid messageId)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ConsumerProbeDbContext>().Inbox.AsNoTracking()
            .Where(row => row.MessageId == messageId)
            .ToListAsync(Cancellation);
    }

    private async Task InsertHandledAsync(Guid messageId)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ConsumerProbeDbContext>();
        db.Handled.Add(new HandledEvent { MessageId = messageId, Type = "in.the.way" });
        await db.SaveChangesAsync(Cancellation);
    }

    private async Task DeleteHandledAsync(Guid messageId)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ConsumerProbeDbContext>().Handled
            .Where(row => row.MessageId == messageId)
            .ExecuteDeleteAsync(Cancellation);
    }

    private Task<List<BasicGetResult>> DeadLettersAsync(Guid messageId) =>
        DeadLettersAsync(message => message.BasicProperties.MessageId == messageId.ToString());

    /// <summary>Everything in the dead letter queue, once a message <paramref name="expected"/> describes is among it.</summary>
    private async Task<List<BasicGetResult>> DeadLettersAsync(Func<BasicGetResult, bool> expected)
    {
        await using var dead = await BrokerProbe.ReadQueueAsync(api.RabbitMqConnectionString, api.Exchange, DeadLetterQueue);
        return await dead.DrainUntilAsync(taken => taken.Any(expected));
    }

    private static List<BasicGetResult> OnlyThese(List<BasicGetResult> messages, Guid messageId) =>
        [.. messages.Where(message => message.BasicProperties.MessageId == messageId.ToString())];

    private static string? Header(BasicGetResult message, string key) =>
        message.BasicProperties.Headers?.TryGetValue(key, out var value) == true
            ? value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : value?.ToString()
            : null;

    /// <summary>Polls until a session of this database waits for a row lock, as 3.3's refresh test does.</summary>
    private async Task WaitUntilAQueryWaitsForALockAsync()
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync(Cancellation);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(10));

        while (true)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
                connection);
            if ((long)(await command.ExecuteScalarAsync(patience.Token))! > 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), patience.Token);
        }
    }
}
