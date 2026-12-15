namespace Banking.Modules.Identity.Contracts;

/// <summary>
/// What another service may ask Identity directly, over HTTP and in its own name rather than a user's (6.3). Everything
/// is under <c>/internal</c>, which the gateway never forwards: from outside the bank these paths do not exist. A
/// contract like the events: a path or a field is never changed in place.
/// </summary>
public static class IdentityInternalApi
{
    /// <summary>
    /// Where a service exchanges its client id and secret for a short-lived access token: OAuth 2.0 client credentials
    /// (RFC 6749 §4.4). The id and secret go in a Basic <c>Authorization</c> header, the request is a form with
    /// <c>grant_type=client_credentials</c> and, optionally, <c>scope</c>.
    /// </summary>
    public const string TokenPath = "internal/oauth/token";

    /// <summary>Lets a service read a user's e-mail address (<see cref="ContactPath"/>).</summary>
    public const string ReadContactScope = "identity.contact.read";

    /// <summary>Every scope Identity grants. A service client may only be given these.</summary>
    public static IReadOnlyList<string> Scopes { get; } = [ReadContactScope];

    /// <summary>A user's e-mail address, as a <see cref="UserContact"/>; 404 if there is no such user.</summary>
    public static string ContactPath(Guid userId) => $"internal/users/{userId}/contact";
}

/// <summary>
/// How to reach a user, for a service with <see cref="IdentityInternalApi.ReadContactScope"/>. Asked every time it is
/// needed and kept nowhere else: the address lives in Identity alone, so a changed address is used from the next e-mail on.
/// </summary>
public sealed record UserContact(string Email);
