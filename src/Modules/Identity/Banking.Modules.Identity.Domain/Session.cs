using Banking.SharedKernel;

namespace Banking.Modules.Identity.Domain;

/// <summary>
/// One sign-in on one device, and the chain of refresh tokens that keeps it alive. Each refresh uses up one token and
/// issues the next. Revoking the session ends the whole chain at once, so it is stored here and not on the tokens: a
/// token being written at the same moment cannot escape it.
/// </summary>
public sealed class Session
{
    private readonly List<ISessionEvent> _events = [];

    private Session(SessionId id, Guid userId, DateTimeOffset startedAt)
    {
        Id = id;
        UserId = userId;
        StartedAt = startedAt;
    }

    public SessionId Id { get; }

    public Guid UserId { get; }

    public DateTimeOffset StartedAt { get; }

    public DateTimeOffset? RevokedAt { get; private set; }

    /// <summary>What happened to this session and was not yet handed to the other modules. Not stored with the session.</summary>
    public IReadOnlyList<ISessionEvent> Events => _events;

    public static Session Start(Guid userId, DateTimeOffset now)
    {
        var session = new Session(SessionId.New(), userId, now);
        session._events.Add(new SessionStartedEvent());
        return session;
    }

    /// <summary>
    /// When the session ends however often it is refreshed: a phone left signed in stays signed in for a while, not for
    /// ever. Measured from the sign-in, so refreshing does not push it back.
    /// </summary>
    public DateTimeOffset EndsAt(TimeSpan sessionLifetime) => StartedAt + sessionLifetime;

    /// <summary>Persistence calls this once the events are stored in the outbox.</summary>
    public void ClearEvents() => _events.Clear();

    /// <summary>
    /// Uses up a token of this session. A token that was already used means two parties hold it, the customer and a
    /// thief, and nobody can tell which one is calling: the session is revoked and both must sign in again. The caller
    /// must save the session on failure too, or the revocation is lost.
    /// </summary>
    /// <param name="token">The token presented.</param>
    /// <param name="now">The time of the request.</param>
    /// <param name="sessionLifetime">How long a session may last from its sign-in (<see cref="EndsAt"/>).</param>
    public Result Redeem(RefreshToken token, DateTimeOffset now, TimeSpan sessionLifetime)
    {
        ArgumentNullException.ThrowIfNull(token);

        if (token.SessionId != Id)
        {
            throw new InvalidOperationException($"Refresh token {token.Id} does not belong to session {Id}.");
        }

        if (RevokedAt is not null)
        {
            return IdentityErrors.InvalidRefreshToken;
        }

        // Only an open session gets here, so a session is revoked for reuse, and says so, once.
        if (token.UsedAt is not null)
        {
            Revoke(now);
            _events.Add(new SessionRevokedForReuseEvent());
            return IdentityErrors.InvalidRefreshToken;
        }

        // Checked after the reuse: a stolen token replayed on an ended session still revokes it and says so.
        if (now >= token.ExpiresAt || now >= EndsAt(sessionLifetime))
        {
            return IdentityErrors.InvalidRefreshToken;
        }

        token.MarkUsed(now);
        return Result.Success();
    }

    /// <summary>Ends the session. Calling it again is harmless and keeps the first time.</summary>
    public void Revoke(DateTimeOffset now) => RevokedAt ??= now;
}
