using Banking.Modules.Identity.Infrastructure.Persistence;
using Banking.SharedKernel.Cleanup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Identity.Infrastructure.Sessions;

/// <summary>
/// Removes sessions that ended more than <see cref="CleanupOptions.SessionRetention"/> ago, revoked or past their
/// absolute lifetime; their refresh tokens go with them (the foreign key cascades). A session still running is kept,
/// however old.
/// </summary>
internal sealed class SessionCleanup(
    IdentityModuleDbContext db,
    IOptions<CleanupOptions> cleanup,
    IOptions<RefreshTokenOptions> sessions) : ICleanupJob
{
    public string Name => "identity.sessions";

    public Task<int> DeleteBatchAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken)
    {
        var endedBefore = now - cleanup.Value.SessionRetention;

        // A session ends at revocation or at its start plus the absolute lifetime, whichever comes first.
        var startedBefore = endedBefore - sessions.Value.SessionLifetime;
        return db.Database.ExecuteSqlAsync(
            $"""
            DELETE FROM identity.sessions WHERE id IN (
                SELECT id FROM identity.sessions WHERE revoked_at < {endedBefore} OR started_at < {startedBefore} LIMIT {batchSize})
            """,
            cancellationToken);
    }
}
