namespace Banking.Modules.Identity.Infrastructure.ServiceClients;

/// <summary>
/// The services that may get a token from Identity in their own name, bound from the <c>ServiceClients</c> section:
/// <c>ServiceClients:{client id}:SecretHashes:0</c>, <c>ServiceClients:{client id}:Scopes:0</c>. Checked when the
/// application starts.
/// </summary>
/// <remarks>
/// In configuration, not in a table: there are as many clients as there are services, they change with a deployment,
/// not at runtime, and a secret store already holds the rest of a deployment's secrets. A bank with many partners
/// registering clients of their own would keep them in a database, behind an admin API.
/// </remarks>
public sealed class ServiceClientsOptions
{
    public const string SectionName = "ServiceClients";

    /// <summary>By client id, compared exactly as written.</summary>
    public Dictionary<string, ServiceClientSettings> Clients { get; } = new(StringComparer.Ordinal);
}

public sealed class ServiceClientSettings
{
    /// <summary>
    /// SHA-256 of each secret the client may present, in hex: the secret itself is held by the client only. Usually one;
    /// two while a secret is replaced, the next one added before the client starts using it.
    /// </summary>
    /// <remarks>
    /// A plain hash, not a slow one like the users' passwords: those exist to make guessing a person's password slow.
    /// A client secret is 32 random bytes, and nobody can guess that, slowly or fast.
    /// </remarks>
    public IList<string> SecretHashes { get; } = new List<string>();

    /// <summary>What the client may do, from <c>IdentityInternalApi.Scopes</c>.</summary>
    public IList<string> Scopes { get; } = new List<string>();
}
