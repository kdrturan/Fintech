using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Options;

namespace Banking.Messaging.Outbox;

/// <summary>
/// Publishes one module's waiting outbox messages, oldest first, and marks each one the broker confirms. A message is
/// marked only after the confirmation, so a crash in between publishes it again on the next round: delivery is at least
/// once, and consumers must recognise a message they have already handled by its id.
/// </summary>
/// <typeparam name="TContext">The module's context; its model must contain the outbox (<c>modelBuilder.AddOutbox()</c>).</typeparam>
public sealed class OutboxRelay<TContext>(
    TContext db,
    IOutboxPublisher<TContext> publisher,
    IOptions<OutboxRelayOptions> options,
    TimeProvider time)
    where TContext : DbContext
{
    /// <returns>How many messages the broker confirmed in this round.</returns>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // FOR UPDATE: the rows stay ours until we have marked them.
        // SKIP LOCKED: a second relay (another instance of the application) takes other rows instead of waiting for ours.
        var waiting = await db.Set<OutboxMessage>()
            .FromSqlRaw(SelectWaiting(), options.Value.BatchSize)
            .ToListAsync(cancellationToken);

        Exception? failure = null;
        foreach (var message in waiting)
        {
            try
            {
                await publisher.PublishAsync(message, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The broker is gone or refused this message. Stop here, but keep what it has already confirmed:
                // rolling those back would only publish them a second time.
                failure = exception;
                break;
            }

            message.MarkPublished(time.GetUtcNow());
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        return waiting.Count(message => message.PublishedAt is not null);
    }

    /// <summary>The module the outbox belongs to, by its schema: <c>ledger</c>, <c>identity</c>, <c>transfers</c>.</summary>
    public string Module => OutboxEntity().GetSchema() ?? typeof(TContext).Name;

    /// <summary>
    /// When the oldest message still waiting happened; null if none waits. Ids grow with time, so the first by id is the
    /// oldest, and the partial index on unpublished ids finds it without reading the published rows.
    /// </summary>
    public Task<DateTimeOffset?> OldestWaitingAsync(CancellationToken cancellationToken) =>
        db.Set<OutboxMessage>()
            .Where(message => message.PublishedAt == null)
            .OrderBy(message => message.Id)
            .Select(message => (DateTimeOffset?)message.OccurredAt)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The table name comes from the context's own model, so every module's relay reads its own schema's outbox. It is
    /// not user input; the batch size is passed as a parameter.
    /// </summary>
    private string SelectWaiting()
    {
        var outbox = OutboxEntity();
        return $"SELECT * FROM \"{outbox.GetSchema()}\".\"{outbox.GetTableName()}\" "
            + "WHERE published_at IS NULL ORDER BY id LIMIT {0} FOR UPDATE SKIP LOCKED";
    }

    private IEntityType OutboxEntity() =>
        db.Model.FindEntityType(typeof(OutboxMessage))
            ?? throw new InvalidOperationException($"{typeof(TContext).Name} has no outbox. Call modelBuilder.AddOutbox().");
}
