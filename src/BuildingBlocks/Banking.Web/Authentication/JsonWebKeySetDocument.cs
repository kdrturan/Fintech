using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace Banking.Web.Authentication;

/// <summary>
/// A JWKS (RFC 7517): the public keys tokens may be signed with. Written out member by member, not by serializing the
/// library's <see cref="JsonWebKey"/>: that type also has members for private parts and certificates, and what this
/// document must never carry should not depend on which of them are empty.
/// </summary>
public sealed record JsonWebKeySetDocument(IReadOnlyList<PublicJsonWebKey> Keys)
{
    /// <summary>The JWKS of these keys. Only their public parameters are read.</summary>
    public static JsonWebKeySetDocument From(IEnumerable<RsaSecurityKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return new JsonWebKeySetDocument([.. keys.Select(PublicJsonWebKey.From)]);
    }
}

/// <summary>One RSA public key: its type, what it is for, the one algorithm it signs with, its id, modulus and exponent.</summary>
public sealed record PublicJsonWebKey(string Kty, string Use, string Alg, string Kid, string N, string E)
{
    public static PublicJsonWebKey From(RsaSecurityKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        RSAParameters parameters = key.Parameters;
        return new PublicJsonWebKey(
            JsonWebAlgorithmsKeyTypes.RSA,
            JsonWebKeyUseNames.Sig,
            SecurityAlgorithms.RsaSha256,
            key.KeyId,
            Base64UrlEncoder.Encode(parameters.Modulus),
            Base64UrlEncoder.Encode(parameters.Exponent));
    }
}
