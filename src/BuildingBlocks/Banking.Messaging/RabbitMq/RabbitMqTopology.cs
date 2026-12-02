using RabbitMQ.Client;

namespace Banking.Messaging.RabbitMq;

/// <summary>
/// The exchanges and queues the publishers and consumers need. Declaring is idempotent: every channel declares them
/// again, so a fresh broker needs no setup script. Changing an argument of an existing queue is refused by the broker
/// (PRECONDITION_FAILED); such a change means deleting the queue, or moving the argument to a broker policy.
/// </summary>
public static class RabbitMqTopology
{
    /// <summary>
    /// How often a consumer's queue hands out a message that keeps failing before dead-lettering it. With the waits in
    /// between (<see cref="Inbox.MessageConsumerOptions.RetryDelay"/>: 1, 2, 4, 8 seconds) five tries ride out about 15
    /// seconds of trouble, such as the database restarting.
    /// </summary>
    public const int MaxDeliveries = 5;

    /// <summary>
    /// The message header that says when the event happened, in Unix milliseconds. The AMQP timestamp property only holds
    /// whole seconds, too coarse for an audit trail.
    /// </summary>
    public const string OccurredAtHeader = "occurred_at";

    /// <summary>
    /// Where a message goes that no queue is bound for. Without it the broker would drop the message silently, and a
    /// message the outbox counts as published would be gone.
    /// </summary>
    public static string UnroutedName(string exchange) => $"{exchange}.unrouted";

    /// <summary>A consumer's queue, such as <c>banking.events.notifications</c>.</summary>
    public static string QueueName(string exchange, string consumer) => $"{exchange}.{consumer}";

    /// <summary>The direct exchange every consumer's dead letters go to, routed by the consumer's queue name.</summary>
    public static string DeadLetterExchangeName(string exchange) => $"{exchange}.dead";

    /// <summary>Where one consumer's dead letters wait for someone to look at them.</summary>
    public static string DeadLetterQueueName(string queue) => $"{queue}.dead";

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

    /// <summary>A consumer's queue, bound to the events it wants, and its dead letter queue.</summary>
    public static async Task DeclareConsumerAsync(
        IChannel channel,
        string exchange,
        string consumer,
        IReadOnlyList<string> bindings,
        TimeSpan deadLetterRetention,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(bindings);

        await DeclareAsync(channel, exchange, cancellationToken);

        var queue = QueueName(exchange, consumer);
        var deadLetters = DeadLetterExchangeName(exchange);
        var deadLetterQueue = DeadLetterQueueName(queue);

        await channel.ExchangeDeclareAsync(deadLetters, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: cancellationToken);
        await channel.QueueDeclareAsync(
            deadLetterQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",

                // A message nobody sent back within this long is dropped by the broker: the dead letter queue has no dead
                // letter queue of its own.
                ["x-message-ttl"] = (long)deadLetterRetention.TotalMilliseconds,
            },
            cancellationToken: cancellationToken);
        await channel.QueueBindAsync(deadLetterQueue, deadLetters, routingKey: queue, cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                // The broker counts how often a message came back, not how often it went out (measured): five deliveries
                // are four returns.
                ["x-delivery-limit"] = MaxDeliveries - 1,
                ["x-dead-letter-exchange"] = deadLetters,
                ["x-dead-letter-routing-key"] = queue,

                // At least once: a dead letter leaves this queue only after the dead letter queue has stored it. The
                // default (at most once) drops it if the dead letter queue cannot take it. Requires reject-publish.
                ["x-dead-letter-strategy"] = "at-least-once",
                ["x-overflow"] = "reject-publish",
            },
            cancellationToken: cancellationToken);

        foreach (var binding in bindings)
        {
            await channel.QueueBindAsync(queue, exchange, binding, cancellationToken: cancellationToken);
        }
    }
}
