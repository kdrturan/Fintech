using System.Security.Cryptography;
using System.Text.Json;
using Banking.Web.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Banking.UnitTests.Web;

/// <summary>The <c>Jwt</c> section as the application reads it when it starts, and the keys it names (6.1, ADR 0038).</summary>
public sealed class JwtSettingsTests
{
    private static readonly string SigningKey = PrivateKey(2048);

    [Fact]
    public void A_signing_key_alone_is_enough_and_its_public_half_is_the_first_validation_key()
    {
        var settings = Settings(("Jwt:SigningKey", SigningKey));

        var key = settings.LocalValidationKeys().ShouldHaveSingleItem();
        key.PrivateKeyStatus.ShouldBe(Microsoft.IdentityModel.Tokens.PrivateKeyStatus.DoesNotExist);
        key.KeyId.ShouldBe(RsaKeys.PublicHalfOfPrivateKey(SigningKey).KeyId);
    }

    [Fact]
    public void A_jwks_url_alone_is_enough_and_gives_no_local_keys()
    {
        var settings = Settings(("Jwt:JwksUrl", "https://bank.example/.well-known/jwks.json"));

        settings.LocalValidationKeys().ShouldBeEmpty();
    }

    [Fact]
    public void Without_a_key_or_a_jwks_url_the_application_does_not_start() =>
        Failures().ShouldContain(failure => failure.Contains("either Jwt:SigningKey", StringComparison.Ordinal));

    [Fact]
    public void A_signing_key_and_a_jwks_url_together_are_refused() =>
        Failures(("Jwt:SigningKey", SigningKey), ("Jwt:JwksUrl", "https://bank.example/.well-known/jwks.json"))
            .ShouldContain(failure => failure.Contains("either Jwt:SigningKey", StringComparison.Ordinal));

    [Theory]
    [InlineData("not base64!")]
    [InlineData("AAAA")]
    public void A_signing_key_that_is_not_an_rsa_private_key_is_refused(string value) =>
        Failures(("Jwt:SigningKey", value)).ShouldContain(failure => failure.StartsWith("Jwt:SigningKey must be", StringComparison.Ordinal));

    [Fact]
    public void A_signing_key_shorter_than_2048_bits_is_refused() =>
        Failures(("Jwt:SigningKey", PrivateKey(1024))).ShouldContain(failure => failure.StartsWith("Jwt:SigningKey must be", StringComparison.Ordinal));

    [Fact]
    public void Additional_public_keys_are_validation_keys_after_the_signing_key()
    {
        var next = PublicKey(PrivateKey(2048));

        var settings = Settings(("Jwt:SigningKey", SigningKey), ("Jwt:AdditionalPublicKeys:0", next));

        settings.LocalValidationKeys().Select(key => key.KeyId).ShouldBe(
            [RsaKeys.PublicHalfOfPrivateKey(SigningKey).KeyId, RsaKeys.PublicKey(next).KeyId]);
    }

    [Fact]
    public void An_additional_key_that_cannot_be_read_is_named_by_its_index() =>
        Failures(("Jwt:SigningKey", SigningKey), ("Jwt:AdditionalPublicKeys:0", PublicKey(PrivateKey(2048))), ("Jwt:AdditionalPublicKeys:1", SigningKey))
            .ShouldContain(failure => failure.StartsWith("Jwt:AdditionalPublicKeys:1 must be", StringComparison.Ordinal));

    [Fact]
    public void The_signing_keys_own_public_key_listed_again_is_refused() =>
        Failures(("Jwt:SigningKey", SigningKey), ("Jwt:AdditionalPublicKeys:0", PublicKey(SigningKey)))
            .ShouldContain(failure => failure.Contains("lists a key twice", StringComparison.Ordinal));

    [Fact]
    public void Additional_keys_do_not_go_with_a_jwks_url() =>
        Failures(("Jwt:JwksUrl", "https://bank.example/.well-known/jwks.json"), ("Jwt:AdditionalPublicKeys:0", PublicKey(SigningKey)))
            .ShouldContain(failure => failure.StartsWith("Jwt:AdditionalPublicKeys only goes", StringComparison.Ordinal));

    [Theory]
    [InlineData("http://banking-api:8080/.well-known/jwks.json", false, false)]
    [InlineData("http://banking-api:8080/.well-known/jwks.json", true, true)]
    [InlineData("https://bank.example/.well-known/jwks.json", false, true)]
    [InlineData("/.well-known/jwks.json", true, false)]
    public void A_jwks_url_must_be_absolute_and_https_unless_http_is_allowed(string url, bool allowHttp, bool accepted)
    {
        var failures = Failures(("Jwt:JwksUrl", url), ("Jwt:AllowHttpJwks", allowHttp.ToString()));

        failures.Any(failure => failure.StartsWith("Jwt:JwksUrl must be", StringComparison.Ordinal)).ShouldBe(!accepted);
    }

    [Fact]
    public void Without_a_service_audience_the_application_does_not_start() =>
        Failures(("Jwt:SigningKey", SigningKey), ("Jwt:ServiceAudience", ""))
            .ShouldContain(failure => failure.StartsWith("Jwt:ServiceAudience must be configured", StringComparison.Ordinal));

    [Fact]
    public void A_service_audience_equal_to_the_users_audience_is_refused() =>
        Failures(("Jwt:SigningKey", SigningKey), ("Jwt:ServiceAudience", "banking-api"))
            .ShouldContain(failure => failure.StartsWith("Jwt:ServiceAudience must differ", StringComparison.Ordinal));

    [Fact]
    public void A_key_has_the_same_id_whether_read_from_its_private_or_its_public_half()
    {
        var privateKey = PrivateKey(2048);

        RsaKeys.PublicHalfOfPrivateKey(privateKey).KeyId.ShouldBe(RsaKeys.PublicKey(PublicKey(privateKey)).KeyId);
        RsaKeys.PublicHalfOfPrivateKey(privateKey).KeyId.ShouldNotBe(RsaKeys.PublicHalfOfPrivateKey(SigningKey).KeyId);
    }

    [Fact]
    public void The_published_key_set_has_public_members_only()
    {
        using var rsa = RSA.Create(2048);
        var withPrivateParts = new Microsoft.IdentityModel.Tokens.RsaSecurityKey(rsa.ExportParameters(includePrivateParameters: true)) { KeyId = "k" };

        var json = JsonSerializer.Serialize(JsonWebKeySetDocument.From([withPrivateParts]), JsonSerializerOptions.Web);

        var key = JsonDocument.Parse(json).RootElement.GetProperty("keys").EnumerateArray().ShouldHaveSingleItem();
        key.EnumerateObject().Select(member => member.Name).ShouldBe(["kty", "use", "alg", "kid", "n", "e"]);
        key.GetProperty("alg").GetString().ShouldBe("RS256");
    }

    /// <summary>The settings as the application gets them: bound, then validated as it would be on start.</summary>
    private static JwtSettings Settings(params (string Key, string Value)[] values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new("Jwt:Issuer", "banking-api"), new("Jwt:Audience", "banking-api"), new("Jwt:ServiceAudience", "banking-internal")])
            .AddInMemoryCollection(values.Select(value => new KeyValuePair<string, string?>(value.Key, value.Value)))
            .Build();

        using var services = new ServiceCollection().AddJwtAuthentication(configuration).BuildServiceProvider();
        return services.GetRequiredService<IOptions<JwtSettings>>().Value;
    }

    /// <summary>Why the application would not start with these settings; empty if it would.</summary>
    private static IReadOnlyList<string> Failures(params (string Key, string Value)[] values)
    {
        try
        {
            _ = Settings(values);
            return [];
        }
        catch (OptionsValidationException exception)
        {
            return [.. exception.Failures];
        }
    }

    private static string PrivateKey(int bits)
    {
        using var rsa = RSA.Create(bits);
        return Convert.ToBase64String(rsa.ExportPkcs8PrivateKey());
    }

    private static string PublicKey(string privateKey)
    {
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKey), out _);
        return Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
    }
}
