using RabbitMQ.Client;

namespace Banking.Messaging.RabbitMq;

/// <summary>
/// The exchanges and queues the publishers need. Declaring is idempotent: every channel declares them again, so a
/// fresh broker needs no setup script.
/// </summary>
public static class RabbitMqTopology
{
    /// <summary>
    /// Where a message goes that no queue is bound for. Without it the broker would drop the message silently, and a
    /// message the outbox counts as published would be gone.
    /// </summary>
    public static string UnroutedName(string exchange) => $"{exchange}.unrouted";

    public static async Task DeclareAsync(IChannel channel, string exchange, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);

        var unrouted = UnroutedName(exchange);
        await channel.ExchangeDeclareAsync(unrouted, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: cancellationToken);

        // A quorum queue: replicated across the cluster's nodes, the recommended durable queue type since RabbitMQ 4.
        await channel.QueueDeclareAsync(
            unrouted,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" },
            cancellationToken: cancellationToken);
        await channel.QueueBindAsync(unrouted, unrouted, routingKey: string.Empty, cancellationToken: cancellationToken);

        await channel.ExchangeDeclareAsync(
            exchange,
            ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            arguments: new Dictionary<string, object?> { ["alternate-exchange"] = unrouted },
            cancellationToken: cancellationToken);
    }
}
