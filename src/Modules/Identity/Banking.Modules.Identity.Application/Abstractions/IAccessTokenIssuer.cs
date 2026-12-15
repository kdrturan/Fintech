namespace Banking.Modules.Identity.Application.Abstractions;

public interface IAccessTokenIssuer
{
    AccessToken Issue(Guid userId, IReadOnlyList<string> roles);

    /// <summary>
    /// A token for a service, in its own name: no user, no role, only the scopes. Made for another audience than a
    /// user's token, so neither kind is accepted where the other belongs.
    /// </summary>
    ServiceAccessToken IssueForService(string clientId, IReadOnlyList<string> scopes);
}

public sealed record AccessToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>A service's token and how long it lives: OAuth's token response says <c>expires_in</c>, not a time.</summary>
public sealed record ServiceAccessToken(string Token, TimeSpan Lifetime);
