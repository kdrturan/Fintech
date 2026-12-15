using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Banking.Modules.Identity.Contracts;
using Banking.Web.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Banking.IntegrationTests;

/// <summary>
/// A service's identity of its own (6.3): it gets a token with its client id and secret (OAuth 2.0 client credentials)
/// and reads users' addresses with it. Service tokens and users' tokens are checked by two schemes with two audiences,
/// so neither kind works where the other belongs.
/// </summary>
public sealed class ServiceIdentityTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private const string NextSecret = "the-next-secret-0123456789abcdef0123456789";

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_service_gets_a_short_lived_token_in_its_own_name_with_its_scope()
    {
        using var response = await TokenAsync(api);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        body.GetProperty("token_type").GetString().ShouldBe("Bearer");
        body.GetProperty("expires_in").GetInt32().ShouldBe(300);
        body.GetProperty("scope").GetString().ShouldBe(IdentityInternalApi.ReadContactScope);

        // RFC 9068's claims for a client acting in its own name; no user, no role.
        var token = new JsonWebToken(body.GetProperty("access_token").GetString());
        token.Audiences.ShouldBe(["banking-internal"]);
        token.Subject.ShouldBe(BankingApiFactory.ServiceClientId);
        token.GetClaim("client_id").Value.ShouldBe(BankingApiFactory.ServiceClientId);
        token.GetClaim("scope").Value.ShouldBe(IdentityInternalApi.ReadContactScope);
        token.TryGetClaim("role", out _).ShouldBeFalse();
        token.Kid.ShouldBe(RsaKeys.KeyId(BankingApiFactory.SigningKey));
        (token.ValidTo - token.IssuedAt).ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task With_its_token_a_service_reads_any_users_address()
    {
        var email = BankingApiFactory.NewEmail();
        var (userId, _) = await api.RegisterAndSignInAsync(email);

        using var response = await ContactAsync(api, userId, await ServiceTokenAsync(api));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await response.Content.ReadFromJsonAsync<UserContact>(Cancellation)).ShouldBe(new UserContact(email));
    }

    [Theory]
    [InlineData("/me")]
    [InlineData("/accounts")]
    [InlineData("/notifications")]
    public async Task A_service_token_is_no_users_token(string path)
    {
        using var client = api.CreateAnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await ServiceTokenAsync(api));

        using var response = await client.SendAsync(request, Cancellation);

        // 401, not 500: the default scheme does not take it, so no endpoint ever looks for a user in it.
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_users_token_does_not_read_addresses_not_even_the_users_own()
    {
        using var own = await ContactAsync(api, api.CustomerId, null, api.CreateClient());
        using var teller = await ContactAsync(api, api.CustomerId, null, api.CreateTellerClient());
        using var nobody = await ContactAsync(api, api.CustomerId, null, api.CreateAnonymousClient());

        own.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        teller.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        nobody.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_service_token_without_the_scope_is_forbidden()
    {
        // Signed by the right key, for the right audience: only the scope is missing.
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "banking-api",
            Audience = "banking-internal",
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new RsaSecurityKey(BankingApiFactory.SigningKey) { KeyId = RsaKeys.KeyId(BankingApiFactory.SigningKey) }, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object> { ["sub"] = "reports", ["client_id"] = "reports", ["scope"] = "identity.contact.readall reports.read" },
        });

        using var response = await ContactAsync(api, api.CustomerId, token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_user_nobody_registered_is_not_found()
    {
        using var response = await ContactAsync(api, Guid.NewGuid(), await ServiceTokenAsync(api));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("errorCode").GetString().ShouldBe("auth.unknown_user");
    }

    [Theory]
    [InlineData(BankingApiFactory.ServiceClientId, "a-wrong-secret-0123456789abcdef0123456789")]
    [InlineData("reports", BankingApiFactory.ServiceSecret)]
    [InlineData(null, null)]
    public async Task An_unknown_client_and_a_wrong_secret_get_the_same_answer(string? clientId, string? secret)
    {
        using var response = await TokenAsync(api, clientId, secret);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldHaveSingleItem().Scheme.ShouldBe("Basic");
        (await response.Content.ReadAsStringAsync(Cancellation)).ShouldBe("""{"error":"invalid_client"}""");
    }

    [Fact]
    public async Task The_secret_is_form_url_encoded_before_it_goes_into_the_header()
    {
        // Sent as it is, the plus reads as a space and the secret is wrong. RFC 6749 §2.3.1 asks for the encoding.
        using var raw = await TokenAsync(api, BankingApiFactory.ServiceClientId, BankingApiFactory.ServiceSecret, encode: false);

        raw.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("password", "unsupported_grant_type")]
    [InlineData("", "invalid_request")]
    public async Task Only_the_client_credentials_grant_is_known(string grantType, string error)
    {
        using var known = await TokenAsync(api, grantType: grantType);
        using var unknown = await TokenAsync(api, "reports", BankingApiFactory.ServiceSecret, grantType: grantType);

        known.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await known.Content.ReadAsStringAsync(Cancellation)).ShouldBe($$"""{"error":"{{error}}"}""");

        // Who asks comes first: a stranger learns nothing about grants.
        unknown.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_client_may_ask_for_its_scope_but_never_for_one_it_is_not_given()
    {
        using var given = await TokenAsync(api, scope: IdentityInternalApi.ReadContactScope);
        using var more = await TokenAsync(api, scope: $"{IdentityInternalApi.ReadContactScope} identity.users.write");

        given.StatusCode.ShouldBe(HttpStatusCode.OK);
        more.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await more.Content.ReadAsStringAsync(Cancellation)).ShouldBe("""{"error":"invalid_scope"}""");
    }

    [Fact]
    public async Task While_a_secret_is_replaced_both_work_and_only_where_the_next_one_is_known()
    {
        await using var changing = api.WithWebHostBuilder(builder =>
            builder.UseSetting("ServiceClients:notifications:SecretHashes:1", BankingApiFactory.HashOf(NextSecret)));

        using var current = await TokenAsync(changing);
        using var next = await TokenAsync(changing, secret: NextSecret);
        using var notYet = await TokenAsync(api, secret: NextSecret);

        current.StatusCode.ShouldBe(HttpStatusCode.OK);
        next.StatusCode.ShouldBe(HttpStatusCode.OK);
        notYet.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Addresses_are_not_rate_limited_but_tokens_are()
    {
        await using var limited = api.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimits:Enabled", "true");
            builder.UseSetting("RateLimits:KeyPrefix", $"test.{Guid.NewGuid():N}");
            builder.UseSetting("RateLimits:Policies:general:PermitLimit", "2");
        });
        var token = await ServiceTokenAsync(limited);

        // A campaign asks for thousands of addresses in a minute; one service, one address, far past the general limit.
        for (var i = 0; i < 5; i++)
        {
            using var contact = await ContactAsync(limited, api.CustomerId, token);
            contact.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var second = await TokenAsync(limited);
        using var third = await TokenAsync(limited);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        third.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("Jwt:ServiceAudience", "", "Jwt:ServiceAudience must be configured")]
    [InlineData("Jwt:ServiceAudience", "banking-api", "Jwt:ServiceAudience must differ from Jwt:Audience")]
    [InlineData("Jwt:ServiceTokenLifetime", "02:00:00", "Jwt:ServiceTokenLifetime")]
    [InlineData("ServiceClients:notifications:SecretHashes:0", BankingApiFactory.ServiceSecret, "ServiceClients:notifications:SecretHashes must be SHA-256")]
    [InlineData("ServiceClients:notifications:Scopes:0", "everything", "ServiceClients:notifications:Scopes may only name")]
    [InlineData("ServiceClients:reports:Scopes:0", IdentityInternalApi.ReadContactScope, "ServiceClients:reports:SecretHashes needs")]
    [InlineData("IdentityClient:BaseUrl", "ftp://identity/", "IdentityClient:BaseUrl")]
    [InlineData("IdentityClient:ClientSecret", "short", "IdentityClient:ClientSecret")]
    [InlineData("IdentityClient:ClientId", "", "IdentityClient:ClientId")]
    [InlineData("IdentityClient:Timeout", "00:01:00", "IdentityClient:Timeout")]
    public void Wrong_service_identity_settings_stop_the_application_from_starting(string key, string value, string expected)
    {
        using var misconfigured = api.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        Should.Throw<Exception>(() => misconfigured.Services).Message.ShouldContain(expected);
    }

    [Fact]
    public void Identity_over_plain_http_needs_to_be_allowed()
    {
        using var misconfigured = api.WithWebHostBuilder(builder => builder
            .UseSetting("IdentityClient:BaseUrl", "http://identity.internal/")
            .UseSetting("IdentityClient:AllowHttp", "false"));

        Should.Throw<Exception>(() => misconfigured.Services).Message.ShouldContain("IdentityClient:BaseUrl");
    }

    /// <summary>A token request as an OAuth client sends it, by default from the Notifications client with its secret.</summary>
    internal static async Task<HttpResponseMessage> TokenAsync(
        WebApplicationFactory<Program> host,
        string? clientId = BankingApiFactory.ServiceClientId,
        string? secret = BankingApiFactory.ServiceSecret,
        string grantType = "client_credentials",
        string? scope = null,
        bool encode = true)
    {
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;

        var form = new List<KeyValuePair<string, string>> { new("grant_type", grantType) };
        if (scope is not null)
        {
            form.Add(new("scope", scope));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/{IdentityInternalApi.TokenPath}") { Content = new FormUrlEncodedContent(form) };
        if (clientId is not null && secret is not null)
        {
            var credentials = encode ? $"{WebUtility.UrlEncode(clientId)}:{WebUtility.UrlEncode(secret)}" : $"{clientId}:{secret}";
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        }

        return await client.SendAsync(request, Cancellation);
    }

    internal static async Task<string> ServiceTokenAsync(WebApplicationFactory<Program> host)
    {
        using var response = await TokenAsync(host);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("access_token").GetString()!;
    }

    /// <summary>Asks for an address with <paramref name="token"/>, or with whatever <paramref name="client"/> already sends.</summary>
    private static async Task<HttpResponseMessage> ContactAsync(WebApplicationFactory<Program> host, Guid userId, string? token, HttpClient? client = null)
    {
        using var http = client ?? host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/{IdentityInternalApi.ContactPath(userId)}");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await http.SendAsync(request, Cancellation);
    }
}
