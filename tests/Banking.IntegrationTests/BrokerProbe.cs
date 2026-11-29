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

    private BrokerProbe(IConnection connection, IChannel channel, string queue)
    {
        _connection = connection;
        _channel = channel;
        _queue = queue;
    }

    /// <summary>Everything published to <paramref name="exchange"/> from now on, through a temporary queue bound to it.</summary>
    public static async Task<BrokerProbe> ListenAsync(string connectionString, string exchange)
    {
        var (connection, channel) = await OpenAsync(connectionString, exchange);
        var queue = await channel.QueueDeclareAsync(cancellationToken: TestContext.Current.CancellationToken);
        await channel.QueueBindAsync(queue.QueueName, exchange, routingKey: "#", cancellationToken: TestContext.Current.CancellationToken);
        return new BrokerProbe(connection, channel, queue.QueueName);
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
        return new BrokerProbe(connection, channel, queue.QueueName);
    }

    /// <summary>What reached no queue and was kept by the alternate exchange.</summary>
    public static async Task<BrokerProbe> ReadUnroutedAsync(string connectionString, string exchange)
    {
        var (connection, channel) = await OpenAsync(connectionString, exchange);
        return new BrokerProbe(connection, channel, RabbitMqTopology.UnroutedName(exchange));
    }

    /// <summary>Takes every message waiting in the queue, in the order the broker holds them.</summary>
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
