using Banking.SharedKernel;

namespace Banking.Modules.Identity.Application.Abstractions;

/// <summary>
/// The services that may ask Identity for a token in their own name, such as Notifications. Not users: a service
/// client has no password, no session and no role, only a secret and the scopes it is given.
/// </summary>
public interface IServiceClients
{
    /// <summary>The client and its scopes, or <c>InvalidClient</c> whether the id is unknown or the secret wrong.</summary>
    Result<ServiceClient> Authenticate(string clientId, string clientSecret);
}

public sealed record ServiceClient(string Id, IReadOnlyList<string> Scopes);
