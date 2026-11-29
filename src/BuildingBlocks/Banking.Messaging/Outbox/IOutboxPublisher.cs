using Microsoft.EntityFrameworkCore;

namespace Banking.Messaging.Outbox;

/// <summary>
/// Hands one outbox message to the broker for the relay of <typeparamref name="TContext"/>. Each relay has a publisher
/// of its own, so each module's messages travel on their own broker channel.
/// </summary>
/// <typeparam name="TContext">The module context whose relay this publisher serves.</typeparam>
public interface IOutboxPublisher<TContext>
    where TContext : DbContext
{
    /// <summary>
    /// Returns only once the broker has confirmed that it stored the message. Throws if the broker refused it or could
    /// not be reached; the message then stays in the outbox for the next round.
    /// </summary>
    Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken);
}
