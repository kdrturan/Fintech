using Microsoft.EntityFrameworkCore;

namespace Banking.Messaging.Inbox;

/// <summary>
/// Handles one delivered message exactly once per consumer, however often the broker delivers it: the inbox row, the
/// handler's change and the commit happen in one transaction.
/// </summary>
/// <typeparam name="TContext">The module's context; its model must contain the inbox (<c>modelBuilder.AddInbox()</c>).</typeparam>
public sealed class InboxProcessor<TContext>(TContext db, IMessageHandler<TContext> handler, ConsumerSettings<TContext> consumer)
    where TContext : DbContext
{
    /// <returns>False if the consumer had already handled the message; nothing was changed.</returns>
    public async Task<bool> ProcessAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // The inbox row comes first, before any work. A second delivery of the same message, even one being handled by
        // another instance at this moment, waits on this insert until the first transaction ends: if it committed, the
        // insert finds the row and inserts nothing; if it rolled back, the insert goes through and the message is
        // handled now.
        var inserted = await db.Database.ExecuteSqlRawAsync(
            InsertInboxRow(),
            [message.Id, consumer.Name, message.Type],
            cancellationToken);

        if (inserted == 0)
        {
            return false;
        }

        await handler.HandleAsync(message, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>The table name comes from the context's model, as for the relay's outbox query.</summary>
    private string InsertInboxRow()
    {
        var inbox = db.Model.FindEntityType(typeof(InboxMessage))
            ?? throw new InvalidOperationException($"{typeof(TContext).Name} has no inbox. Call modelBuilder.AddInbox().");

        return $"INSERT INTO \"{inbox.GetSchema()}\".\"{inbox.GetTableName()}\" (message_id, consumer, type) "
            + "VALUES ({0}, {1}, {2}) ON CONFLICT DO NOTHING";
    }
}
