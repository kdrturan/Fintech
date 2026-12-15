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
public sealed class DeadLetterReplayTests(NotificationsServiceFactory service) : IClassFixture<NotificationsServiceFactory>, IAsyncLifetime
{
    private readonly BankingApiFactory _bank = service.Bank;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private string NotificationsQueue => RabbitMqTopology.QueueName(_bank.Exchange, NotificationsModule.ConsumerName);

    private string AuditQueue => RabbitMqTopology.QueueName(_bank.Exchange, AuditModule.ConsumerName);

    public async ValueTask InitializeAsync()
    {
        await service.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>().DeclareAsync(Cancellation);
        await _bank.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>().DeclareAsync(Cancellation);
        await BrokerProbe.PurgeAsync(
            _bank.RabbitMqConnectionString,
            _bank.Exchange,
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
        await BrokerProbe.PublishAsync(_bank.RabbitMqConnectionString, _bank.Exchange, "ledger.account_credited.v1", "{not json", first.ToString());
        await BrokerProbe.PublishAsync(_bank.RabbitMqConnectionString, _bank.Exchange, "ledger.account_credited.v1", "{not json", second.ToString());
        await ConsumeAllAsync();
        await BrokerProbe.PurgeAsync(_bank.RabbitMqConnectionString, _bank.Exchange, AuditQueue);
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Cancellation);
        await WaitForAsync(async () => await channel.MessageCountAsync(RabbitMqTopology.DeadLetterQueueName(NotificationsQueue), Cancellation) == 2);

        (await DeadLetterReplay.ReplayAsync(connection, _bank.Exchange, NotificationsModule.ConsumerName, second, Cancellation)).ShouldBe(1);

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
        await BrokerProbe.PublishAsync(_bank.RabbitMqConnectionString, _bank.Exchange, "ledger.account_credited.v1", "{not json", Guid.CreateVersion7().ToString());
        await BrokerProbe.PublishAsync(_bank.RabbitMqConnectionString, _bank.Exchange, "ledger.account_credited.v1", "{not json", Guid.CreateVersion7().ToString());
        await ConsumeAllAsync();
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Cancellation);
        await WaitForAsync(async () => await channel.MessageCountAsync(RabbitMqTopology.DeadLetterQueueName(NotificationsQueue), Cancellation) == 2);

        using var output = new StringWriter();
        var exit = await OpsCommands.RunAsync(
            ["dead-letters", "replay", NotificationsModule.ConsumerName],
            name => name switch
            {
                "ConnectionStrings__RabbitMq" => _bank.RabbitMqConnectionString,
                "RabbitMq__Exchange" => _bank.Exchange,
                _ => null,
            },
            output,
            Cancellation);

        exit.ShouldBe(0);
        output.ToString().ShouldContain("2 dead letter(s) of notifications sent back to its queue.");
        await WaitForAsync(async () => await channel.MessageCountAsync(NotificationsQueue, Cancellation) == 2);
        (await channel.MessageCountAsync(RabbitMqTopology.DeadLetterQueueName(NotificationsQueue), Cancellation)).ShouldBe(0u);
        await BrokerProbe.PurgeAsync(_bank.RabbitMqConnectionString, _bank.Exchange, NotificationsQueue);
    }

    [Fact]
    public async Task A_consumer_that_does_not_exist_sends_nothing_anywhere()
    {
        await using var connection = await ConnectAsync();

        await Should.ThrowAsync<OperationInterruptedException>(() =>
            DeadLetterReplay.ReplayAsync(connection, _bank.Exchange, "notifications_typo", null, Cancellation));
    }

    private async Task ConsumeAllAsync()
    {
        var consumer = service.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
        while (await consumer.ConsumeOnceAsync(Cancellation))
        {
        }
    }

    private Task<IConnection> ConnectAsync() =>
        new ConnectionFactory { Uri = new Uri(_bank.RabbitMqConnectionString) }.CreateConnectionAsync(Cancellation);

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
