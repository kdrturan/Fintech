using System.Security.Cryptography;
using Banking.Modules.Identity.Application.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Banking.Modules.Identity.Infrastructure.Tokens;

/// <summary>
/// Issues RS256-signed JWTs. Signing needs the private key; checking a signature needs only the public half, which the
/// API publishes at <c>/.well-known/jwks.json</c>. The token's header names the key by its id (<c>kid</c>), so a key
/// can be replaced while tokens signed by the old one are still valid (ADR 0038).
/// The token carries the user id and roles only: its payload is readable by anyone who holds it.
/// </summary>
internal sealed class JwtAccessTokenIssuer : IAccessTokenIssuer
{
    // The claim name Banking.Web validates roles with (JwtAuthentication.RoleClaim).
    private const string RoleClaim = "role";

    // The claim names Banking.Web checks service tokens with (ServiceAuthentication).
    private const string ClientIdClaim = "client_id";

    private const string ScopeClaim = "scope";

    private readonly AccessTokenOptions _options;
    private readonly TimeProvider _time;
    private readonly SigningCredentials _credentials;
    private readonly JsonWebTokenHandler _handler = new();

    public JwtAccessTokenIssuer(IOptions<AccessTokenOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options.Value;
        _time = time;

        // The key is handed over as parameters, not as an RSA object: this issuer is a singleton used by many requests
        // at once, and RSA objects are not documented as thread-safe. Parameters are plain data, safe to share.
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(_options.SigningKey), out _);
        var key = new RsaSecurityKey(rsa.ExportParameters(includePrivateParameters: true))
        {
            KeyId = KeyId(rsa.ExportParameters(includePrivateParameters: false)),
        };
        _credentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256);
    }

    /// <summary>
    /// The RFC 7638 thumbprint of the public key, base64url: the same id <c>Banking.Web</c> gives the key when it checks
    /// and publishes it. This module cannot use that code (Infrastructure does not see the web building blocks), so the
    /// one line is repeated; an integration test holds the two together.
    /// </summary>
    internal static string KeyId(RSAParameters publicParameters) =>
        Base64UrlEncoder.Encode(JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(publicParameters)).ComputeJwkThumbprint());

    public AccessToken Issue(Guid userId, IReadOnlyList<string> roles)
    {
        // JWT times are whole seconds; round down so ExpiresAt matches the token's "exp" exactly.
        var now = DateTimeOffset.FromUnixTimeSeconds(_time.GetUtcNow().ToUnixTimeSeconds());
        var expiresAt = now + _options.AccessTokenLifetime;

        var token = _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            SigningCredentials = _credentials,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = userId.ToString(),
                [JwtRegisteredClaimNames.Jti] = Guid.CreateVersion7().ToString(),
                [RoleClaim] = roles.ToArray(),
            },
        });

        return new AccessToken(token, expiresAt);
    }

    /// <summary>
    /// The claims RFC 9068 gives an access token issued to a client in its own name: <c>sub</c> and <c>client_id</c>
    /// are both the client, <c>scope</c> is one space-separated string. No role: a role describes a person at the bank.
    /// </summary>
    public ServiceAccessToken IssueForService(string clientId, IReadOnlyList<string> scopes)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(_time.GetUtcNow().ToUnixTimeSeconds());

        var token = _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.ServiceAudience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = (now + _options.ServiceTokenLifetime).UtcDateTime,
            SigningCredentials = _credentials,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = clientId,
                [ClientIdClaim] = clientId,
                [JwtRegisteredClaimNames.Jti] = Guid.CreateVersion7().ToString(),
                [ScopeClaim] = string.Join(' ', scopes),
            },
        });

        return new ServiceAccessToken(token, _options.ServiceTokenLifetime);
    }
}
