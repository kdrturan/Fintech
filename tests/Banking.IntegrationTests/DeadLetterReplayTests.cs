using Banking.Messaging.Operations;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Audit.Infrastructure;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Ops;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Banking.IntegrationTests;

/// <summary>
/// Sending dead letters back (5.8): to the consumer whose dead letters they are and to no other, all of them or one,
/// without the broker's record of their earlier deliveries.
/// </summary>
public sealed class DeadLetterReplayTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>, IAsyncLifetime
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private string NotificationsQueue => RabbitMqTopology.QueueName(api.Exchange, NotificationsModule.ConsumerName);

    private string AuditQueue => RabbitMqTopology.QueueName(api.Exchange, AuditModule.ConsumerName);

    public async ValueTask InitializeAsync()
    {
        await api.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>().DeclareAsync(Cancellation);
        await api.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>().DeclareAsync(Cancellation);
        await BrokerProbe.PurgeAsync(
            api.RabbitMqConnectionString,
            api.Exchange,
            NotificationsQueue,
            RabbitMqTopology.DeadLetterQueueName(NotificationsQueue),
            AuditQueue,
            RabbitMqTopology.DeadLetterQueueName(AuditQueue));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task One_dead_letter_goes_back_to_its_consumer_alone_and_the_others_stay()
    {
        // Two messages Notifications cannot read: straight into its dead letter queue. Audit takes its own copies.
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        await BrokerProbe.PublishAsync(api.RabbitMqConnectionString, api.Exchange, "ledger.account_credited.v1", "{not json", first.ToString());
        await BrokerProbe.PublishAsync(api.RabbitMqConnectionString, api.Exchange, "ledger.account_credited.v1", "{not json", second.ToString());
        await ConsumeAllAsync<NotificationsDbContext>();
        await BrokerProbe.PurgeAsync(api.RabbitMqConnectionString, api.Exchange, AuditQueue);
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Cancellation);
        await WaitForAsync(async () => await channel.MessageCountAsync(RabbitMqTopology.DeadLetterQueueName(NotificationsQueue), Cancellation) == 2);

        (await DeadLetterReplay.ReplayAsync(connection, api.Exchange, NotificationsModule.ConsumerName, second, Cancellation)).ShouldBe(1);

        // A quorum queue takes a message handed back a moment later; the counts are waited for, not read once.
        await WaitForAsync(async () => await channel.MessageCountAsync(NotificationsQueue, Cancellation) == 1);
        await WaitForAsync(async () => await channel.MessageCountAsync(RabbitMqTopology.DeadLetterQueueName(NotificationsQueue), Cancellation) == 1);
        (await channel.MessageCountAsync(AuditQueue, Cancellation)).ShouldBe(0u);

        // The same message, without the broker's record of its deaths and deliveries: a consumer would read an old
        // delivery count as tries used up. (x-dotnet-pub-seq-no is the client's own, on every message it publishes with
        // confirms tracked.)
        var back = (await channel.BasicGetAsync(NotificationsQueue, autoAck: true, Cancellation)).ShouldNotBeNull();
        back.BasicProperties.MessageId.ShouldBe(second.ToString());
        back.BasicProperties.Type.ShouldBe("ledger.account_credited.v1");
        var headers = (back.BasicProperties.Headers ?? new Dictionary<string, object?>()).Keys;
        headers.ShouldNotContain(key => key == "x-death" || key.StartsWith("x-first-death", StringComparison.Ordinal) || key.StartsWith("x-last-death", StringComparison.Ordinal));
        headers.ShouldNotContain("x-delivery-count");
    }

    [Fact]
    public async Task Every_dead_letter_of_a_consumer_goes_back_through_the_command_line()
    {
        await BrokerProbe.PublishAsync(api.RabbitMqConnectionString, api.Exchange, "ledger.account_credited.v1", "{not json", Guid.CreateVersion7().ToString());
        await BrokerProbe.PublishAsync(api.RabbitMqConnectionString, api.Exchange, "ledger.account_credited.v1", "{not json", Guid.CreateVersion7().ToString());
        await ConsumeAllAsync<NotificationsDbContext>();
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Cancellation);
        await WaitForAsync(async () => await channel.MessageCountAsync(RabbitMqTopology.DeadLetterQueueName(NotificationsQueue), Cancellation) == 2);

        using var output = new StringWriter();
        var exit = await OpsCommands.RunAsync(
            ["dead-letters", "replay", NotificationsModule.ConsumerName],
            name => name switch
            {
                "ConnectionStrings__RabbitMq" => api.RabbitMqConnectionString,
                "RabbitMq__Exchange" => api.Exchange,
                _ => null,
            },
            output,
            Cancellation);

        exit.ShouldBe(0);
        output.ToString().ShouldContain("2 dead letter(s) of notifications sent back to its queue.");
        await WaitForAsync(async () => await channel.MessageCountAsync(NotificationsQueue, Cancellation) == 2);
        (await channel.MessageCountAsync(RabbitMqTopology.DeadLetterQueueName(NotificationsQueue), Cancellation)).ShouldBe(0u);
        await BrokerProbe.PurgeAsync(api.RabbitMqConnectionString, api.Exchange, NotificationsQueue);
    }

    [Fact]
    public async Task A_consumer_that_does_not_exist_sends_nothing_anywhere()
    {
        await using var connection = await ConnectAsync();

        await Should.ThrowAsync<OperationInterruptedException>(() =>
            DeadLetterReplay.ReplayAsync(connection, api.Exchange, "notifications_typo", null, Cancellation));
    }

    private async Task ConsumeAllAsync<TContext>()
        where TContext : Microsoft.EntityFrameworkCore.DbContext
    {
        var consumer = api.Services.GetRequiredService<RabbitMqConsumer<TContext>>();
        while (await consumer.ConsumeOnceAsync(Cancellation))
        {
        }
    }

    private Task<IConnection> ConnectAsync() =>
        new ConnectionFactory { Uri = new Uri(api.RabbitMqConnectionString) }.CreateConnectionAsync(Cancellation);

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), Cancellation);
        }

        throw new ShouldAssertException("The condition never held.");
    }
}
