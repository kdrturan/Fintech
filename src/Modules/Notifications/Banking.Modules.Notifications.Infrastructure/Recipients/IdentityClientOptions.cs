namespace Banking.Modules.Notifications.Infrastructure.Recipients;

/// <summary>
/// How this module reaches Identity to ask for addresses, in its own name: the client id and secret Identity knows it
/// by (<c>ServiceClients</c> there). Checked when the application starts.
/// </summary>
public sealed class IdentityClientOptions
{
    public const string SectionName = "IdentityClient";

    /// <summary>The HTTP client that fetches tokens. Named so tests can point it at the in-memory server.</summary>
    public const string TokenClientName = "Banking.Identity.Token";

    /// <summary>The HTTP client that asks for addresses, with a token on every request.</summary>
    public const string DirectoryClientName = "Banking.Identity";

    /// <summary>The shortest secret accepted: 32 random bytes as hex are 64 characters, as base64 44.</summary>
    public const int MinimumSecretLength = 32;

    /// <summary>
    /// Where Identity answers. In the monolith that is the monolith itself: the address goes over HTTP already, so
    /// moving Notifications out (6.4) changes this setting and nothing else.
    /// </summary>
    public Uri? BaseUrl { get; set; }

    /// <summary>
    /// Lets <see cref="BaseUrl"/> be plain http. The secret and the customers' addresses travel this way, so only
    /// between services on a private network, or on this machine.
    /// </summary>
    public bool AllowHttp { get; set; }

    public string ClientId { get; set; } = "notifications";

    /// <summary>Never in the repository: user-secrets in development, a secret store in production.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>
    /// How long one request to Identity may take. The notification's row stays locked meanwhile, as it does while the
    /// mail server answers, so a stuck Identity must not hold it for long.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    internal bool HasUsableBaseUrl() =>
        BaseUrl is { IsAbsoluteUri: true } url && (url.Scheme == Uri.UriSchemeHttps || (AllowHttp && url.Scheme == Uri.UriSchemeHttp));
}
