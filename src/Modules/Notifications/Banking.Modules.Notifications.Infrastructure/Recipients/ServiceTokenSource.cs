using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using Banking.Modules.Identity.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Notifications.Infrastructure.Recipients;

/// <summary>
/// This service's own access token, from Identity's token endpoint (OAuth 2.0 client credentials). One for the whole
/// process: it is fetched when first needed and used by every request until shortly before it expires. Without the
/// cache every e-mail would cost two requests to Identity instead of one.
/// </summary>
/// <remarks>
/// Asks for <see cref="IdentityInternalApi.ReadContactScope"/> only, even if the client is given more one day: a token
/// that leaks can do no more than the calls it was fetched for.
/// </remarks>
internal sealed partial class ServiceTokenSource(
    IHttpClientFactory httpClients,
    IOptions<IdentityClientOptions> options,
    TimeProvider time,
    ILogger<ServiceTokenSource> logger) : IDisposable
{
    /// <summary>
    /// How long before it expires a token is no longer used. A request that leaves with a token that has seconds left
    /// may arrive with one that has none.
    /// </summary>
    internal static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    // One fetch at a time: when the token runs out, the requests waiting for one share the next, instead of each
    // fetching its own.
    private readonly SemaphoreSlim _fetching = new(1, 1);

    private Cached? _current;

    /// <exception cref="HttpRequestException">Identity cannot be reached or refused to give a token.</exception>
    public async Task<string> GetAsync(CancellationToken cancellationToken)
    {
        if (Usable(Volatile.Read(ref _current)) is { } token)
        {
            return token;
        }

        await _fetching.WaitAsync(cancellationToken);
        try
        {
            // Another request may have fetched one while this one waited.
            if (Usable(_current) is { } fetched)
            {
                return fetched;
            }

            var next = await FetchAsync(cancellationToken);
            Volatile.Write(ref _current, next);
            return next.Token;
        }
        finally
        {
            _fetching.Release();
        }
    }

    /// <summary>
    /// The token was refused although it had not expired: Identity no longer accepts its key, say. The next request
    /// fetches a new one. Only if it is still the current one: another request may have replaced it already.
    /// </summary>
    public void Forget(string token)
    {
        var current = Volatile.Read(ref _current);
        if (current is not null && current.Token == token)
        {
            Interlocked.CompareExchange(ref _current, null, current);
        }
    }

    public void Dispose() => _fetching.Dispose();

    private string? Usable(Cached? cached) => cached is not null && time.GetUtcNow() < cached.RenewAt ? cached.Token : null;

    private async Task<Cached> FetchAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, IdentityInternalApi.TokenPath)
        {
            Content = new FormUrlEncodedContent(
            [
                new("grant_type", "client_credentials"),
                new("scope", IdentityInternalApi.ReadContactScope),
            ]),
        };

        // Each half form-url-encoded before the two are joined (RFC 6749 §2.3.1): a colon in the secret stays its own.
        var credentials = $"{WebUtility.UrlEncode(settings.ClientId)}:{WebUtility.UrlEncode(settings.ClientSecret)}";
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));

        using var http = httpClients.CreateClient(IdentityClientOptions.TokenClientName);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // The status only: the answer is OAuth's error code at most, and a 401 means this service's secret is wrong.
            throw new HttpRequestException($"Identity gave no token to {settings.ClientId}: {(int)response.StatusCode}.", null, response.StatusCode);
        }

        var issued = await response.Content.ReadFromJsonAsync<TokenDto>(cancellationToken);
        if (issued is not { AccessToken.Length: > 0, ExpiresIn: > 0 })
        {
            throw new HttpRequestException("Identity's token response had no token or no lifetime.");
        }

        // A minute before it expires, or halfway through a token that lives two minutes or less.
        var lifetime = TimeSpan.FromSeconds(issued.ExpiresIn);
        var renewAt = time.GetUtcNow() + (lifetime > 2 * RenewBefore ? lifetime - RenewBefore : lifetime / 2);
        LogFetched(settings.ClientId, renewAt);
        return new Cached(issued.AccessToken, renewAt);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Fetched a service token for {ClientId}; it is renewed at {RenewAt}.")]
    private partial void LogFetched(string clientId, DateTimeOffset renewAt);

    private sealed record Cached(string Token, DateTimeOffset RenewAt);

    private sealed record TokenDto(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
