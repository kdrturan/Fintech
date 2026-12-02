using Banking.SharedKernel.Cleanup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Banking.Messaging.Inbox;

/// <summary>
/// Removes a module's inbox rows once <see cref="CleanupOptions.InboxRetention"/> has passed. The inbox is what
/// recognises a message handled before, so it must remember an id for as long as a copy of that message can still
/// arrive: the longest a copy waits is in a dead letter queue, and the retention is checked to be longer than that.
/// </summary>
internal sealed class InboxCleanup<TContext>(TContext db, IOptions<CleanupOptions> options) : ICleanupJob
    where TContext : DbContext
{
    public string Name => $"{Table.Schema}.{Table.Name}";

    public Task<int> DeleteBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync(DeleteHandled(), [now - options.Value.InboxRetention, batchSize], cancellationToken);

    /// <summary>The table name comes from the context's model, not from input; the values are parameters.</summary>
    private string DeleteHandled() =>
        $"DELETE FROM \"{Table.Schema}\".\"{Table.Name}\" WHERE (message_id, consumer) IN ("
        + $"SELECT message_id, consumer FROM \"{Table.Schema}\".\"{Table.Name}\" WHERE handled_at < {{0}} LIMIT {{1}})";

    private (string? Schema, string? Name) Table
    {
        get
        {
            var inbox = db.Model.FindEntityType(typeof(InboxMessage))
                ?? throw new InvalidOperationException($"{typeof(TContext).Name} has no inbox. Call modelBuilder.AddInbox().");
            return (inbox.GetSchema(), inbox.GetTableName());
        }
    }
}
