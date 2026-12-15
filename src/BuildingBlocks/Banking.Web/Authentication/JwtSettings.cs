using Microsoft.IdentityModel.Tokens;

namespace Banking.Web.Authentication;

/// <summary>
/// What every API needs to check an access token: who issued it, who it is for, and the keys that may have signed it.
/// Bound from the <c>Jwt</c> configuration section. The Identity module reads the same section to issue tokens.
/// </summary>
/// <remarks>
/// The keys come from one of two places, never both (ADR 0038):
/// <list type="bullet">
/// <item>Where tokens are issued: <see cref="SigningKey"/>, plus <see cref="AdditionalPublicKeys"/> during a rotation.
/// Their public halves are checked locally and published at <c>/.well-known/jwks.json</c>.</item>
/// <item>A service that only checks tokens: <see cref="JwksUrl"/>. It never holds a private key, so it cannot make a
/// token, only check one.</item>
/// </list>
/// </remarks>
public sealed class JwtSettings
{
    public const string SectionName = "Jwt";

    public string Issuer { get; set; } = string.Empty;

    public string Audience { get; set; } = string.Empty;

    /// <summary>
    /// The audience of tokens a service gets in its own name (<see cref="ServiceAuthentication"/>). Never the same as
    /// <see cref="Audience"/>: then a service's token would pass for a user's on every customer endpoint.
    /// </summary>
    public string ServiceAudience { get; set; } = string.Empty;

    /// <summary>
    /// The RSA private key that signs new tokens, as base64 of its PKCS#8 encoding. It never goes into the repository:
    /// user-secrets in development, a secret store in production.
    /// </summary>
    public string SigningKey { get; set; } = string.Empty;

    /// <summary>
    /// Public keys accepted and published besides the signing key's, as base64 of their SubjectPublicKeyInfo encoding:
    /// the next key before it starts signing, the previous one until its last token has expired. Public halves only:
    /// a key that no longer signs, or does not sign yet, has no reason to be here with its private half.
    /// </summary>
    public IList<string> AdditionalPublicKeys { get; } = new List<string>();

    /// <summary>Where a service that does not issue tokens reads the keys: the issuer's <c>/.well-known/jwks.json</c>.</summary>
    public Uri? JwksUrl { get; set; }

    /// <summary>
    /// Lets <see cref="JwksUrl"/> be plain http. Whoever can change that answer on the way can sign tokens of their own,
    /// so only between services on a private network, and only when set on purpose.
    /// </summary>
    public bool AllowHttpJwks { get; set; }

    /// <summary>
    /// The public keys this host checks signatures with, and publishes: the signing key's first, each with its key id.
    /// Empty for a service that reads them from <see cref="JwksUrl"/>.
    /// </summary>
    public IReadOnlyList<RsaSecurityKey> LocalValidationKeys()
    {
        if (string.IsNullOrWhiteSpace(SigningKey))
        {
            return [];
        }

        return [RsaKeys.PublicHalfOfPrivateKey(SigningKey), .. AdditionalPublicKeys.Select(RsaKeys.PublicKey)];
    }
}
