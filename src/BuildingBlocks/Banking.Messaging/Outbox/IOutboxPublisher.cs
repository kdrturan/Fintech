namespace Banking.Messaging.Outbox;

/// <summary>Hands one outbox message to the broker.</summary>
public interface IOutboxPublisher
{
    /// <summary>
    /// Returns only once the broker has confirmed that it stored the message. Throws if the broker refused it or could
    /// not be reached; the message then stays in the outbox for the next round.
    /// </summary>
    Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken);
}
