using Banking.SharedKernel.Cleanup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Web.Idempotency;

/// <summary>Removes keys whose request completed more than <see cref="CleanupOptions.IdempotencyRetention"/> ago.</summary>
internal sealed class CompletedIdempotencyKeys(IdempotencyDbContext db, IOptions<CleanupOptions> options) : ICleanupJob
{
    public string Name => "idempotency.requests (completed)";

    public Task<int> DeleteBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync(
            $"""
            DELETE FROM idempotency.requests WHERE (user_id, key) IN (
                SELECT user_id, key FROM idempotency.requests WHERE completed_at < {now - options.Value.IdempotencyRetention} LIMIT {batchSize})
            """,
            cancellationToken);
}

/// <summary>
/// Gives back keys whose request never completed: its process died between claiming the key and recording the outcome
/// (docs/adr/0012). Until now such a key answered every retry with 409, for ever. After
/// <see cref="CleanupOptions.AbandonedIdempotencyAfter"/> it is removed, and a retry with it runs the request again.
/// Decided in 5.7. Transfers and deposits work out their own id from the key (5.10), so their retry finds what the dead
/// request did and moves no money a second time; opening an account opens a second one. Every key given back is logged
/// as a warning, so that such a case can be looked into.
/// </summary>
internal sealed partial class AbandonedIdempotencyKeys(
    IdempotencyDbContext db,
    IOptions<CleanupOptions> options,
    ILogger<AbandonedIdempotencyKeys> logger) : ICleanupJob
{
    public string Name => "idempotency.requests (abandoned)";

    public async Task<int> DeleteBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken)
    {
        var released = await db.Database.ExecuteSqlAsync(
            $"""
            DELETE FROM idempotency.requests WHERE (user_id, key) IN (
                SELECT user_id, key FROM idempotency.requests
                WHERE status_code IS NULL AND created_at < {now - options.Value.AbandonedIdempotencyAfter} LIMIT {batchSize})
            """,
            cancellationToken);

        if (released > 0)
        {
            LogReleased(released);
        }

        return released;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Gave back {Count} Idempotency-Key(s) whose request never finished; a retry with one runs its request again.")]
    private partial void LogReleased(int count);
}
