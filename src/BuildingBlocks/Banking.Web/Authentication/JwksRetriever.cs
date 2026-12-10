using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Banking.Web.Authentication;

/// <summary>
/// Reads a bare JWKS document for the bearer handler. The handler expects an OpenID Connect discovery document, which
/// names the JWKS; this API is not an OpenID Connect provider and publishes only the keys, so this retriever builds the
/// configuration from them. The handler's configuration manager caches it, and fetches it again when a token names a
/// key it does not know.
/// </summary>
internal sealed class JwksRetriever(string issuer) : IConfigurationRetriever<OpenIdConnectConfiguration>
{
    public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(string address, IDocumentRetriever retriever, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(retriever);

        var keys = new JsonWebKeySet(await retriever.GetDocumentAsync(address, cancel));
        var configuration = new OpenIdConnectConfiguration { Issuer = issuer, JwksUri = address, JsonWebKeySet = keys };

        // Only keys meant for signatures (use "sig", or no use given) become signing keys.
        foreach (var key in keys.GetSigningKeys())
        {
            configuration.SigningKeys.Add(key);
        }

        return configuration;
    }
}
