using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Banking.Modules.Notifications.Infrastructure.Recipients;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// The real API, in memory, on a database of its own. Used as a class fixture: one per test class.
/// The background loops (recovery job, outbox relay, consumer subscriptions, notification delivery, audit verification, cleanup) are off; tests run a round themselves when they need one.
/// It publishes to a RabbitMQ exchange of its own, so classes do not see each other's messages, and keeps its rate limit
/// counters under a Valkey key prefix of its own. Rate limits are off: tests send more requests in a second than a
/// customer would; <see cref="RateLimitingTests"/> turns them on.
/// Every client it creates is signed in as the class's own customer, unless it asks to be anonymous.
/// Notifications reaches Identity through the in-memory server, with a client secret of its own.
/// </summary>
public sealed class BankingApiFactory(PostgresFixture postgres, RabbitMqFixture rabbitMq, ValkeyFixture valkey, MailpitFixture mailpit) : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Password = "Correct-Horse-9";

    public const string TellerEmail = "teller@example.com";

    /// <summary>
    /// The key the API signs tokens with in tests: made fresh for every test run, never stored anywhere.
    /// Tests use it to build tokens of their own, valid or deliberately broken. Kept as parameters, not as an RSA
    /// object: test classes run in parallel, and an RSA object used for the first time by several threads can fail.
    /// </summary>
    public static RSAParameters SigningKey { get; } = CreateKey();

    /// <summary>
    /// The audit chain's key in tests, fixed for the run like <see cref="SigningKey"/>. Made inside ConfigureWebHost, every
    /// host derived with WithWebHostBuilder would get a key of its own, and the records it wrote would read as altered.
    /// </summary>
    public static string AuditChainKey { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// The Notifications service's client secret in tests. It holds a plus, a slash and a colon on purpose: each must
    /// survive the Basic header's form-url-encoding (RFC 6749 §2.3.1).
    /// </summary>
    public const string ServiceSecret = "test+secret/with:colon=0123456789abcdef0123456789";

    public const string ServiceClientId = "notifications";

    private string? _accessToken;

    private string? _tellerToken;

    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>The same database as the owner of its tables, for tests that break things on purpose (<see cref="AsOwnerAsync"/>).</summary>
    public string OwnerConnectionString { get; private set; } = string.Empty;

    public string RabbitMqConnectionString => rabbitMq.ConnectionString;

    public string ValkeyConnectionString => valkey.ConnectionString;

    /// <summary>The exchange this factory's API publishes to.</summary>
    public string Exchange { get; } = $"test.{Guid.NewGuid():N}";

    /// <summary>The user every client of this factory is signed in as.</summary>
    public Guid CustomerId { get; private set; }

    public async ValueTask InitializeAsync()
    {
        (ConnectionString, OwnerConnectionString) = await postgres.CreateDatabaseAsync();
        (CustomerId, _accessToken) = await RegisterAndSignInAsync(NewEmail());
        _tellerToken = await SignInAsync(TellerEmail);
    }

    /// <summary>The class's customer, with a teller at hand for paying cash in.</summary>
    public BankingClient CreateBankingClient() => new(CreateClient(), CreateTellerClient());

    /// <summary>Another customer, for testing that one customer cannot reach what belongs to another.</summary>
    public async Task<(Guid UserId, BankingClient Client)> CreateOtherCustomerAsync()
    {
        var (userId, accessToken) = await RegisterAndSignInAsync(NewEmail());
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return (userId, new BankingClient(client, CreateTellerClient()));
    }

    /// <summary>A client signed in as the teller that the API created from its configuration when it started.</summary>
    public HttpClient CreateTellerClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _tellerToken);
        return client;
    }

    /// <summary>A client without a token, for the endpoints anyone may call and for testing what happens without one.</summary>
    public HttpClient CreateAnonymousClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    public async Task<(Guid UserId, string AccessToken)> RegisterAndSignInAsync(string email)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var client = CreateAnonymousClient();

        using var registered = await client.PostAsJsonAsync("/auth/register", new { email, password = Password }, cancellation);
        registered.StatusCode.ShouldBe(HttpStatusCode.Created);
        var user = (await registered.Content.ReadFromJsonAsync<RegisteredUserDto>(cancellation))!;

        return (user.Id, await SignInAsync(email));
    }

    private async Task<string> SignInAsync(string email)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var client = CreateAnonymousClient();

        using var signedIn = await client.PostAsJsonAsync("/auth/login", new { email, password = Password }, cancellation);
        signedIn.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await signedIn.Content.ReadFromJsonAsync<LoginDto>(cancellation))!.AccessToken;
    }

    /// <summary>
    /// Runs SQL as the owner of the tables: renaming a table, adding a trigger, switching triggers off. The API connects
    /// as the application role and can do none of that, which is the point of 5.6.
    /// </summary>
    public async Task AsOwnerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Banking", ConnectionString);
        builder.UseSetting("TransferRecovery:Enabled", "false");
        builder.UseSetting("AuditVerification:Enabled", "false");
        builder.UseSetting("OutboxRelay:Enabled", "false");
        builder.UseSetting("MessageConsumers:Enabled", "false");
        builder.UseSetting("NotificationDelivery:Enabled", "false");
        builder.UseSetting("Cleanup:Enabled", "false");
        builder.UseSetting("Reconciliation:Enabled", "false");
        builder.UseSetting("ConnectionStrings:RabbitMq", rabbitMq.ConnectionString);
        builder.UseSetting("RabbitMq:Exchange", Exchange);
        builder.UseSetting("ConnectionStrings:Valkey", ValkeyConnectionString);
        builder.UseSetting("Smtp:Host", mailpit.Host);
        builder.UseSetting("Smtp:Port", mailpit.SmtpPort.ToString(CultureInfo.InvariantCulture));
        builder.UseSetting("Smtp:Security", "None");
        builder.UseSetting("RateLimits:Enabled", "false");
        builder.UseSetting("RateLimits:KeyPrefix", Exchange);
        builder.UseSetting("SeedTeller:Email", TellerEmail);
        builder.UseSetting("SeedTeller:Password", Password);
        using var rsa = RSA.Create(SigningKey);
        builder.UseSetting("Jwt:SigningKey", Convert.ToBase64String(rsa.ExportPkcs8PrivateKey()));
        builder.UseSetting("AuditChain:Key", AuditChainKey);

        // Notifications asks the API itself for addresses, over HTTP, as it will once it runs apart (6.3, 6.4).
        builder.UseSetting("ServiceClients:notifications:SecretHashes:0", HashOf(ServiceSecret));
        builder.UseSetting("IdentityClient:BaseUrl", "http://localhost/");
        builder.UseSetting("IdentityClient:AllowHttp", "true");
        builder.UseSetting("IdentityClient:ClientSecret", ServiceSecret);
        builder.ConfigureTestServices(services =>
        {
            foreach (var name in new[] { IdentityClientOptions.TokenClientName, IdentityClientOptions.DirectoryClientName })
            {
                services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(InMemoryServer);
            }
        });
    }

    /// <summary>A handler that sends to the in-memory server of whichever host asks: a derived host reaches itself, not this one.</summary>
    public static HttpMessageHandler InMemoryServer(IServiceProvider services) =>
        ((TestServer)services.GetRequiredService<IServer>()).CreateHandler();

    /// <summary>What Identity is configured with in place of a client's secret.</summary>
    public static string HashOf(string secret) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret)));

    private static RSAParameters CreateKey()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportParameters(includePrivateParameters: true);
    }

    protected override void ConfigureClient(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        base.ConfigureClient(client);

        if (_accessToken is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        }
    }

    async ValueTask IAsyncDisposable.DisposeAsync() => await base.DisposeAsync();
}
