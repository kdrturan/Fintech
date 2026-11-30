namespace Banking.Modules.Identity.Contracts;

/// <summary>
/// Published when a user signs in with a password and a session starts. Refreshing a session is not a sign-in and is
/// not announced. See <see cref="UserRegistered"/> for the rules of a contract.
/// </summary>
/// <param name="UserId">The user who signed in.</param>
/// <param name="SessionId">The session the sign-in started; later events about it carry the same id.</param>
public sealed record SignedIn(Guid UserId, Guid SessionId)
{
    public const string EventType = "identity.signed_in.v1";
}
