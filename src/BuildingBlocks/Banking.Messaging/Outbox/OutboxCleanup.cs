using Banking.SharedKernel.Cleanup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Banking.Messaging.Outbox;

/// <summary>
/// Removes a module's published outbox rows once <see cref="CleanupOptions.OutboxRetention"/> has passed: the broker
/// has the message, and nothing reads the row any more. A row still waiting is never removed, however old.
/// </summary>
internal sealed class OutboxCleanup<TContext>(TContext db, IOptions<CleanupOptions> options) : ICleanupJob
    where TContext : DbContext
{
    public string Name => $"{Table.Schema}.{Table.Name}";

    public Task<int> DeleteBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync(DeletePublished(), [now - options.Value.OutboxRetention, batchSize], cancellationToken);

    /// <summary>The table name comes from the context's model, as for the relay, not from input; the values are parameters.</summary>
    private string DeletePublished() =>
        $"DELETE FROM \"{Table.Schema}\".\"{Table.Name}\" WHERE id IN ("
        + $"SELECT id FROM \"{Table.Schema}\".\"{Table.Name}\" WHERE published_at < {{0}} ORDER BY id LIMIT {{1}})";

    private (string? Schema, string? Name) Table
    {
        get
        {
            var outbox = db.Model.FindEntityType(typeof(OutboxMessage))
                ?? throw new InvalidOperationException($"{typeof(TContext).Name} has no outbox. Call modelBuilder.AddOutbox().");
            return (outbox.GetSchema(), outbox.GetTableName());
        }
    }
}
