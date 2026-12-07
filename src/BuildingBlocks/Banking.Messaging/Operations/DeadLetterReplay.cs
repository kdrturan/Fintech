using Banking.Messaging.RabbitMq;
using RabbitMQ.Client;

namespace Banking.Messaging.Operations;

/// <summary>
/// Sends a consumer's dead letters back to its queue, once whatever made them fail is fixed (faz-5-kararlar §10). An
/// operator runs it with Banking.Ops; it is not an HTTP endpoint, so it adds nothing an attacker could reach.
/// </summary>
public static class DeadLetterReplay
{
    /// <param name="connection">A connection to the broker, with the rights of an operator.</param>
    /// <param name="exchange">The events exchange, such as <c>banking.events</c>.</param>
    /// <param name="consumer">The consumer whose dead letters go back, such as <c>notifications</c>.</param>
    /// <param name="messageId">Only this message; every dead letter of the consumer when null.</param>
    /// <param name="cancellationToken">Cancels the replay; a message taken but not yet sent back returns to the dead letter queue.</param>
    /// <returns>How many messages went back.</returns>
    public static async Task<int> ReplayAsync(IConnection connection, string exchange, string consumer, Guid? messageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var queue = RabbitMqTopology.QueueName(exchange, consumer);
        var deadLetters = RabbitMqTopology.DeadLetterQueueName(queue);

        // With confirms: a dead letter is removed only after the broker has stored its copy in the queue.
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            cancellationToken);

        // Both must exist: a typo in the consumer's name fails here, instead of sending messages nowhere.
        await channel.QueueDeclarePassiveAsync(deadLetters, cancellationToken);
        await channel.QueueDeclarePassiveAsync(queue, cancellationToken);

        var replayed = 0;
        while (await channel.BasicGetAsync(deadLetters, autoAck: false, cancellationToken) is { } message)
        {
            if (messageId is { } wanted && message.BasicProperties.MessageId != wanted.ToString())
            {
                // Left unacknowledged: the next get returns the next message, not this one again, and the broker puts
                // every unacknowledged message back in the dead letter queue when the channel closes below.
                continue;
            }

            // To the consumer's own queue through the default exchange, which routes by queue name: only this consumer
            // gets it again, not every consumer bound to the events exchange.
            await channel.BasicPublishAsync(
                exchange: string.Empty,
                routingKey: queue,
                mandatory: true,
                basicProperties: Fresh(message.BasicProperties),
                body: message.Body.ToArray(),
                cancellationToken: cancellationToken);
            await channel.BasicAckAsync(message.DeliveryTag, multiple: false, cancellationToken);
            replayed++;
        }

        return replayed;
    }

    /// <summary>
    /// The message's own properties (its id, type, time and trace), without the broker's: the x- headers record its
    /// deaths and its deliveries, and a consumer reading an old delivery count would think its tries were used up.
    /// </summary>
    private static BasicProperties Fresh(IReadOnlyBasicProperties dead) =>
        new(dead)
        {
            Headers = dead.Headers?
                .Where(header => !header.Key.StartsWith("x-", StringComparison.Ordinal))
                .ToDictionary(header => header.Key, header => header.Value),
        };
}
