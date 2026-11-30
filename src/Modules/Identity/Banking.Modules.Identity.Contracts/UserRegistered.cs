namespace Banking.Modules.Identity.Contracts;

/// <summary>
/// Published when a customer registers. Carries no e-mail address: the address is personal data and stays in the
/// Identity module (KVKK); whoever needs to reach the user asks Identity. A contract: other modules, and later other
/// services, rely on it. Fields are never removed or given a new meaning; a breaking change is a new type with a new
/// version.
/// </summary>
/// <param name="UserId">The new user.</param>
public sealed record UserRegistered(Guid UserId)
{
    public const string EventType = "identity.user_registered.v1";
}
