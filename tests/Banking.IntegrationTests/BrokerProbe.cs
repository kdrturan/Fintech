using System.Text;
using Banking.Messaging.RabbitMq;
using RabbitMQ.Client;

namespace Banking.IntegrationTests;

/// <summary>
/// A queue of the test's own on the broker, to see what was really published. The relay returns only after the broker
/// confirmed every message, and a confirmed message is already in every queue it was routed to, so reading right after
/// a relay round needs no waiting.
/// </summary>
public sealed class BrokerProbe : IAsyncDisposable
{
    private readonly IConnection _connection;
    private readonly IChannel _channel;
    private readonly string _queue;
    private readonly bool _ownsQueue;

    private BrokerProbe(IConnection connection, IChannel channel, string queue, bool ownsQueue)
    {
        _connection = connection;
        _channel = channel;
        _queue = queue;
        _ownsQueue = ownsQueue;
    }

    /// <summary>Everything published to <paramref name="exchange"/> from now on, through a temporary queue bound to it.</summary>
    public static async Task<BrokerProbe> ListenAsync(string connectionString, string exchange)
    {
        var (connection, channel) = await OpenAsync(connectionString, exchange);
        var queue = await channel.QueueDeclareAsync(cancellationToken: TestContext.Current.CancellationToken);
        await channel.QueueBindAsync(queue.QueueName, exchange, routingKey: "#", cancellationToken: TestContext.Current.CancellationToken);
        return new BrokerProbe(connection, channel, queue.QueueName, ownsQueue: true);
    }

    /// <summary>
    /// A queue that is always full and refuses what is published to it: the broker answers every message routed here
    /// with a nack, which only a publisher with confirms ever hears about.
    /// </summary>
    public static async Task<BrokerProbe> RefuseEverythingAsync(string connectionString, string exchange)
    {
        var (connection, channel) = await OpenAsync(connectionString, exchange);
        var queue = await channel.QueueDeclareAsync(
            arguments: new Dictionary<string, object?> { ["x-max-length"] = 0, ["x-overflow"] = "reject-publish" },
            cancellationToken: TestContext.Current.CancellationToken);
        await channel.QueueBindAsync(queue.QueueName, exchange, routingKey: "#", cancellationToken: TestContext.Current.CancellationToken);
        return new BrokerProbe(connection, channel, queue.QueueName, ownsQueue: true);
    }

    /// <summary>What reached no queue and was kept by the alternate exchange.</summary>
    public static async Task<BrokerProbe> ReadUnroutedAsync(string connectionString, string exchange)
    {
        var (connection, channel) = await OpenAsync(connectionString, exchange);
        return new BrokerProbe(connection, channel, RabbitMqTopology.UnroutedName(exchange), ownsQueue: false);
    }

    /// <summary>Any queue, read without taking it over: it stays when the probe is gone.</summary>
    public static async Task<BrokerProbe> ReadQueueAsync(string connectionString, string exchange, string queue)
    {
        var (connection, channel) = await OpenAsync(connectionString, exchange);
        return new BrokerProbe(connection, channel, queue, ownsQueue: false);
    }

    /// <summary>
    /// Publishes a message as another module's relay would, with confirms, so it is in its queues when this returns.
    /// Tests use it for what the outbox never writes: the same message twice, a broken payload, a message without an id.
    /// </summary>
    public static async Task PublishAsync(
        string connectionString,
        string exchange,
        string routingKey,
        string body,
        string? messageId,
        IDictionary<string, object?>? headers = null)
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var connection = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync(cancellation);
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            cancellation);
        await RabbitMqTopology.DeclareAsync(channel, exchange, cancellation);

        var properties = new BasicProperties { MessageId = messageId, Type = routingKey, ContentType = "application/json", Persistent = true, Headers = headers };
        await channel.BasicPublishAsync(exchange, routingKey, mandatory: true, properties, Encoding.UTF8.GetBytes(body), cancellation);
    }

    /// <summary>Empties queues left with messages by an earlier test of the class.</summary>
    public static async Task PurgeAsync(string connectionString, string exchange, params string[] queues)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var (connection, channel) = await OpenAsync(connectionString, exchange);
        await using (connection)
        await using (channel)
        {
            foreach (var queue in queues)
            {
                await channel.QueuePurgeAsync(queue, cancellation);
            }
        }
    }

    /// <summary>Deletes the exchange, as an operator could in the management UI; its bindings go with it.</summary>
    public static async Task DeleteExchangeAsync(string connectionString, string exchange)
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var connection = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync(cancellation);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellation);
        await channel.ExchangeDeleteAsync(exchange, cancellationToken: cancellation);
    }

    /// <summary>Takes every message waiting in the queue, in the order the broker holds them.</summary>
    /// <summary>
    /// Takes messages until <paramref name="until"/> holds for all taken so far, or five seconds pass; returns them all.
    /// For a dead letter queue: a consumer's reject returns before the queue has moved the message there (measured:
    /// right after the reject the dead letter queue was still empty in 57 of 100 tries), so one look can come too early.
    /// Not needed after a publish with confirms, which return only once the message is in its queues.
    /// </summary>
    public async Task<List<BasicGetResult>> DrainUntilAsync(Func<IReadOnlyList<BasicGetResult>, bool> until)
    {
        ArgumentNullException.ThrowIfNull(until);
        var taken = new List<BasicGetResult>();
        var giveUp = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (true)
        {
            taken.AddRange(await DrainAsync());
            if (until(taken) || DateTimeOffset.UtcNow > giveUp)
            {
                return taken;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        }
    }

    public async Task<List<BasicGetResult>> DrainAsync()
    {
        var messages = new List<BasicGetResult>();
        while (await _channel.BasicGetAsync(_queue, autoAck: true, TestContext.Current.CancellationToken) is { } message)
        {
            messages.Add(message);
        }

        return messages;
    }

    public async ValueTask DisposeAsync()
    {
        // The broker deletes a temporary queue when its connection closes, but on its own time: a publish right after
        // the close can still reach it. Deleting it here returns only once it is gone, bindings and all.
        if (_ownsQueue)
        {
            await _channel.QueueDeleteAsync(_queue, cancellationToken: TestContext.Current.CancellationToken);
        }

        await _channel.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static async Task<(IConnection, IChannel)> OpenAsync(string connectionString, string exchange)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var connection = await new ConnectionFactory { Uri = new Uri(connectionString) }.CreateConnectionAsync(cancellation);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellation);

        // The same declaration as the publisher's, so the queue can be bound before anything is published.
        await RabbitMqTopology.DeclareAsync(channel, exchange, cancellation);
        return (connection, channel);
    }
}
