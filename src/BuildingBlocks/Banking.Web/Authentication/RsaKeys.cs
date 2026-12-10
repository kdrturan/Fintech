using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace Banking.Web.Authentication;

/// <summary>
/// Reads the RSA keys of the <c>Jwt</c> section and names them. A key's id is its RFC 7638 thumbprint: a hash of its
/// public half. Nobody has to make up an id or keep it in step with the key; the Identity module computes the same id
/// when it signs, and a validator finds the key a token names without trying them all.
/// </summary>
public static class RsaKeys
{
    /// <summary>Below this a key is refused. 2048 bits is the minimum NIST accepts until 2030.</summary>
    public const int MinimumBits = 2048;

    /// <summary>The public half of a base64 PKCS#8 private key, with its key id.</summary>
    public static RsaSecurityKey PublicHalfOfPrivateKey(string base64Pkcs8)
    {
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(base64Pkcs8), out _);
        return Named(rsa.ExportParameters(includePrivateParameters: false));
    }

    /// <summary>A base64 SubjectPublicKeyInfo public key, with its key id.</summary>
    public static RsaSecurityKey PublicKey(string base64SubjectPublicKeyInfo)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(base64SubjectPublicKeyInfo), out _);
        return Named(rsa.ExportParameters(includePrivateParameters: false));
    }

    /// <summary>The RFC 7638 thumbprint of a public key, base64url: the <c>kid</c> of the tokens it signs.</summary>
    public static string KeyId(RSAParameters publicParameters)
    {
        var publicKey = new RsaSecurityKey(new RSAParameters { Modulus = publicParameters.Modulus, Exponent = publicParameters.Exponent });
        return Base64UrlEncoder.Encode(JsonWebKeyConverter.ConvertFromRSASecurityKey(publicKey).ComputeJwkThumbprint());
    }

    internal static bool IsUsablePrivateKey(string base64Pkcs8)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(base64Pkcs8), out _);
            return rsa.KeySize >= MinimumBits;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            return false;
        }
    }

    internal static bool IsUsablePublicKey(string base64SubjectPublicKeyInfo)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(base64SubjectPublicKeyInfo), out _);
            return rsa.KeySize >= MinimumBits;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            return false;
        }
    }

    // Parameters, not an RSA object: the key is shared by every request, and RSA objects are not documented as
    // thread-safe. Parameters are plain data.
    private static RsaSecurityKey Named(RSAParameters publicParameters) =>
        new(publicParameters) { KeyId = KeyId(publicParameters) };
}
