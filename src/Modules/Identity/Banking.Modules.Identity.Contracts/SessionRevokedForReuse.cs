namespace Banking.Modules.Identity.Contracts;

/// <summary>
/// Published when a refresh token is used a second time and its session is revoked: two parties held the token, so
/// one of them may be a thief, and the user has to sign in again. Announced once per session. See
/// <see cref="UserRegistered"/> for the rules of a contract.
/// </summary>
/// <param name="UserId">The user whose session was revoked.</param>
/// <param name="SessionId">The session, as <see cref="SignedIn"/> announced it.</param>
public sealed record SessionRevokedForReuse(Guid UserId, Guid SessionId)
{
    public const string EventType = "identity.session_revoked_for_reuse.v1";
}
