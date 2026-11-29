using Microsoft.EntityFrameworkCore;

namespace Banking.Messaging.Inbox;

/// <summary>
/// What a module does with the messages its consumer receives. The handler changes the module's data through its
/// context and does not need to save: <see cref="InboxProcessor{TContext}"/> saves the change together with the inbox
/// row, in one transaction, and only then is the message acknowledged.
/// </summary>
/// <typeparam name="TContext">The module context the consumer belongs to.</typeparam>
public interface IMessageHandler<TContext>
    where TContext : DbContext
{
    /// <summary>
    /// Throw <see cref="UnreadableMessageException"/> (or use <see cref="IncomingMessage.Read{T}"/>) for a message that
    /// can never be handled; any other exception sends the message back to be tried again.
    /// </summary>
    Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken);
}
