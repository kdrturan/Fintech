using Microsoft.Extensions.Options;

namespace Banking.Web.Authentication;

/// <summary>
/// Checks the <c>Jwt</c> section when the application starts, and says exactly what is wrong: a host that cannot check
/// tokens should not start and answer every request with 401.
/// </summary>
internal sealed class JwtSettingsValidation : IValidateOptions<JwtSettings>
{
    public ValidateOptionsResult Validate(string? name, JwtSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.Issuer) || string.IsNullOrWhiteSpace(options.Audience))
        {
            failures.Add("Jwt:Issuer and Jwt:Audience must be configured.");
        }

        if (string.IsNullOrWhiteSpace(options.ServiceAudience))
        {
            failures.Add("Jwt:ServiceAudience must be configured: the audience of the tokens services get in their own name.");
        }
        else if (string.Equals(options.ServiceAudience, options.Audience, StringComparison.Ordinal))
        {
            failures.Add("Jwt:ServiceAudience must differ from Jwt:Audience, or a service's token would pass for a user's.");
        }

        var signs = !string.IsNullOrWhiteSpace(options.SigningKey);
        var reads = options.JwksUrl is not null;

        if (signs == reads)
        {
            failures.Add("Configure either Jwt:SigningKey, where tokens are issued, or Jwt:JwksUrl, in a service that only checks them. See the README.");
        }

        if (signs && !RsaKeys.IsUsablePrivateKey(options.SigningKey))
        {
            failures.Add($"Jwt:SigningKey must be a base64 PKCS#8 RSA private key of at least {RsaKeys.MinimumBits} bits. See the README.");
        }

        if (reads)
        {
            if (options.AdditionalPublicKeys.Count > 0)
            {
                failures.Add("Jwt:AdditionalPublicKeys only goes with Jwt:SigningKey; a service that reads Jwt:JwksUrl takes every key from there.");
            }

            if (!IsAllowed(options.JwksUrl!, options.AllowHttpJwks))
            {
                failures.Add("Jwt:JwksUrl must be an absolute https URL; http only with Jwt:AllowHttpJwks, between services on a private network.");
            }
        }

        failures.AddRange(AdditionalKeyFailures(options));

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static IEnumerable<string> AdditionalKeyFailures(JwtSettings options)
    {
        for (var index = 0; index < options.AdditionalPublicKeys.Count; index++)
        {
            if (!RsaKeys.IsUsablePublicKey(options.AdditionalPublicKeys[index]))
            {
                yield return $"Jwt:AdditionalPublicKeys:{index} must be a base64 SubjectPublicKeyInfo RSA public key of at least {RsaKeys.MinimumBits} bits.";
            }
        }

        // Only when every key could be read: a key listed twice, or the signing key listed again, is a slip in the
        // rotation steps, and the published set would carry the same id twice.
        if (options.AdditionalPublicKeys.All(RsaKeys.IsUsablePublicKey)
            && !string.IsNullOrWhiteSpace(options.SigningKey) && RsaKeys.IsUsablePrivateKey(options.SigningKey))
        {
            var ids = options.LocalValidationKeys().Select(key => key.KeyId).ToList();
            if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            {
                yield return "Jwt:AdditionalPublicKeys lists a key twice, or the signing key's own public key.";
            }
        }
    }

    private static bool IsAllowed(Uri url, bool allowHttp) =>
        url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeHttps || (allowHttp && url.Scheme == Uri.UriSchemeHttp));
}
