using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Banking.Web.Authentication;

/// <summary>
/// The published keys, for a service that reads <see cref="JwtSettings.JwksUrl"/>; null where tokens are issued.
/// One for both schemes, so the key set is fetched and cached once.
/// </summary>
internal sealed class SigningKeySource(IOptions<JwtSettings> jwt, IHttpClientFactory httpClients)
{
    public ConfigurationManager<OpenIdConnectConfiguration>? Jwks { get; } = jwt.Value.JwksUrl is { } url
        ? new ConfigurationManager<OpenIdConnectConfiguration>(
            url.AbsoluteUri,
            new JwksRetriever(jwt.Value.Issuer),
            new HttpDocumentRetriever(httpClients.CreateClient(JwtAuthentication.JwksClientName)) { RequireHttps = !jwt.Value.AllowHttpJwks })
        {
            AutomaticRefreshInterval = JwtAuthentication.JwksRefreshInterval,
        }
        : null;
}
