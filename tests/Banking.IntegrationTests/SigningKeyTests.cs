using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Banking.Web.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Banking.IntegrationTests;

/// <summary>
/// The keys behind the tokens (6.1, ADR 0038): the API publishes their public halves, each token names its key, a key
/// is replaced in three steps without signing anyone out, and a service that holds no private key checks tokens with
/// the published keys. Hosts derived from the class's API stand for instances at a different step of a rotation; they
/// share its database, so a user registered on one can sign in on another.
/// </summary>
public sealed class SigningKeyTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    /// <summary>The key that replaces the test signing key in the rotation tests.</summary>
    private static readonly RSAParameters NextKey = CreateKey();

    private static readonly string[] CustomerRole = ["Customer"];

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static string CurrentKeyId => RsaKeys.KeyId(BankingApiFactory.SigningKey);

    private static string NextKeyId => RsaKeys.KeyId(NextKey);

    [Fact]
    public async Task The_api_publishes_the_public_half_of_its_signing_key_to_anyone()
    {
        using var client = api.CreateAnonymousClient();
        using var response = await client.GetAsync("/.well-known/jwks.json", Cancellation);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.Public.ShouldBeTrue();
        response.Headers.CacheControl.MaxAge.ShouldBe(TimeSpan.FromMinutes(5));

        var keys = await KeysAsync(response);
        var key = keys.ShouldHaveSingleItem();
        key.EnumerateObject().Select(member => member.Name).ShouldBe(["kty", "use", "alg", "kid", "n", "e"]);
        key.GetProperty("kid").GetString().ShouldBe(CurrentKeyId);
        key.GetProperty("n").GetString().ShouldBe(Base64UrlEncoder.Encode(BankingApiFactory.SigningKey.Modulus));
    }

    [Fact]
    public async Task An_issued_token_names_the_published_key_it_was_signed_with()
    {
        var (_, accessToken) = await api.RegisterAndSignInAsync(BankingApiFactory.NewEmail());

        // The Identity module computes the id on its own (it cannot see Banking.Web); this holds the two together.
        new JsonWebToken(accessToken).Kid.ShouldBe(CurrentKeyId);
        (await PublishedKeyIdsAsync(api)).ShouldBe([CurrentKeyId]);
    }

    [Fact]
    public async Task A_token_without_a_key_id_is_still_accepted()
    {
        // Tokens issued before key ids live 15 minutes after the change; without an id every key is tried.
        (await GetMeAsync(api, Token(BankingApiFactory.SigningKey, named: false))).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Rotation_step_1_publishes_and_accepts_the_next_key_before_it_signs()
    {
        await using var published = api.WithWebHostBuilder(builder => builder.UseSetting("Jwt:AdditionalPublicKeys:0", PublicKey(NextKey)));

        (await PublishedKeyIdsAsync(published)).ShouldBe([CurrentKeyId, NextKeyId]);
        (await GetMeAsync(published, Token(NextKey))).ShouldBe(HttpStatusCode.OK);

        // An instance still without the next key refuses it: why every instance takes step 1 before any takes step 2.
        (await GetMeAsync(api, Token(NextKey))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Rotation_step_2_signs_with_the_next_key_and_still_accepts_the_previous_one()
    {
        await using var rotated = api.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Jwt:SigningKey", PrivateKey(NextKey));
            builder.UseSetting("Jwt:AdditionalPublicKeys:0", PublicKey(BankingApiFactory.SigningKey));
        });
        var email = BankingApiFactory.NewEmail();
        var (_, previousToken) = await api.RegisterAndSignInAsync(email);

        var nextToken = await SignInAsync(rotated, email);

        new JsonWebToken(nextToken).Kid.ShouldBe(NextKeyId);
        (await PublishedKeyIdsAsync(rotated)).ShouldBe([NextKeyId, CurrentKeyId]);
        (await GetMeAsync(rotated, previousToken)).ShouldBe(HttpStatusCode.OK);
        (await GetMeAsync(rotated, nextToken)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Rotation_step_3_refuses_the_tokens_of_the_removed_key()
    {
        await using var done = api.WithWebHostBuilder(builder => builder.UseSetting("Jwt:SigningKey", PrivateKey(NextKey)));
        var (_, previousToken) = await api.RegisterAndSignInAsync(BankingApiFactory.NewEmail());

        (await PublishedKeyIdsAsync(done)).ShouldBe([NextKeyId]);
        (await GetMeAsync(done, previousToken)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_service_without_a_private_key_accepts_the_apis_tokens_by_its_published_keys()
    {
        await using var service = JwksOnlyService();
        var (_, accessToken) = await api.RegisterAndSignInAsync(BankingApiFactory.NewEmail());

        (await GetMeAsync(service, accessToken)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_service_without_a_private_key_refuses_a_token_signed_by_a_key_the_api_does_not_publish()
    {
        await using var service = JwksOnlyService();

        (await GetMeAsync(service, Token(NextKey))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// The API again, but as a service that only checks tokens: no signing key, the keys read from the class's API.
    /// Its JWKS client is wired to that API's in-memory server, which has no network address.
    /// </summary>
    private WebApplicationFactory<Program> JwksOnlyService() => api.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Jwt:SigningKey", string.Empty);
        builder.UseSetting("Jwt:JwksUrl", "http://localhost/.well-known/jwks.json");
        builder.UseSetting("Jwt:AllowHttpJwks", "true");
        builder.ConfigureTestServices(services => services
            .AddHttpClient(JwtAuthentication.JwksClientName)
            .ConfigurePrimaryHttpMessageHandler(() => api.Server.CreateHandler()));
    });

    private static async Task<HttpStatusCode> GetMeAsync(WebApplicationFactory<Program> host, string accessToken)
    {
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request, Cancellation);
        return response.StatusCode;
    }

    private static async Task<string> SignInAsync(WebApplicationFactory<Program> host, string email)
    {
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsJsonAsync("/auth/login", new { email, password = BankingApiFactory.Password }, Cancellation);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("accessToken").GetString()!;
    }

    private static async Task<IReadOnlyList<string?>> PublishedKeyIdsAsync(WebApplicationFactory<Program> host)
    {
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/.well-known/jwks.json", Cancellation);
        return [.. (await KeysAsync(response)).Select(key => key.GetProperty("kid").GetString())];
    }

    private static async Task<IReadOnlyList<JsonElement>> KeysAsync(HttpResponseMessage response)
    {
        var document = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        return [.. document.GetProperty("keys").EnumerateArray()];
    }

    /// <summary>A token like the API's own, signed by <paramref name="key"/> and naming it, unless told not to.</summary>
    private string Token(RSAParameters key, bool named = true) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "banking-api",
        Audience = "banking-api",
        Expires = DateTime.UtcNow.AddMinutes(15),
        SigningCredentials = new SigningCredentials(new RsaSecurityKey(key) { KeyId = named ? RsaKeys.KeyId(key) : null }, SecurityAlgorithms.RsaSha256),
        Claims = new Dictionary<string, object>
        {
            [JwtRegisteredClaimNames.Sub] = api.CustomerId.ToString(),
            ["role"] = CustomerRole,
        },
    });

    private static RSAParameters CreateKey()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportParameters(includePrivateParameters: true);
    }

    private static string PrivateKey(RSAParameters key)
    {
        using var rsa = RSA.Create(key);
        return Convert.ToBase64String(rsa.ExportPkcs8PrivateKey());
    }

    private static string PublicKey(RSAParameters key)
    {
        using var rsa = RSA.Create(key);
        return Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
    }
}
