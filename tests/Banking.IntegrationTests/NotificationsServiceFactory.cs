using System.Globalization;
using System.Net.Http.Headers;
using Banking.Modules.Notifications.Infrastructure.Recipients;
using Banking.Web.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// The real Notifications service (6.4), in memory, next to a bank of its own (<see cref="Bank"/>). They share what they
/// share in production and nothing else: the exchange, Valkey, and Identity's HTTP endpoints, which the service reaches
/// through the bank's in-memory server. Each has its own database, with its own roles.
/// Used as a class fixture, like <see cref="BankingApiFactory"/>, and like there the background loops are off.
/// </summary>
public sealed class NotificationsServiceFactory(PostgresFixture postgres, RabbitMqFixture rabbitMq, ValkeyFixture valkey, MailpitFixture mailpit)
    : WebApplicationFactory<ServiceProgram>, IAsyncLifetime
{
    /// <summary>Every HTTP client the service has that goes to the bank: for the keys, for its token, for addresses.</summary>
    private static readonly string[] ClientsOfIdentity =
        [JwtAuthentication.JwksClientName, IdentityClientOptions.TokenClientName, IdentityClientOptions.DirectoryClientName];

    public BankingApiFactory Bank { get; } = new(postgres, rabbitMq, valkey);

    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>The same database as the owner of its tables, for tests that break things on purpose (<see cref="AsOwnerAsync"/>).</summary>
    public string OwnerConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        (ConnectionString, OwnerConnectionString) = await postgres.CreateNotificationsDatabaseAsync();
        await Bank.InitializeAsync();
    }

    /// <summary>A client of the service that sends the same token as a client of the bank.</summary>
    public HttpClient CreateClientOf(BankingClient customer)
    {
        ArgumentNullException.ThrowIfNull(customer);
        return CreateClientWith(customer.Http.DefaultRequestHeaders.Authorization);
    }

    public HttpClient CreateClientWith(AuthenticationHeaderValue? authorization)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = authorization;
        return client;
    }

    public Task SqlAsync(string sql) => ExecuteAsync(ConnectionString, sql);

    /// <summary>As the owner of the tables: the service's own role may not rename one.</summary>
    public Task AsOwnerAsync(string sql) => ExecuteAsync(OwnerConnectionString, sql);

    /// <summary>Sends what the service asks Identity to another handler, such as one that watches or answers itself.</summary>
    public static void SendToIdentityThrough(IWebHostBuilder builder, Func<HttpMessageHandler> handler) =>
        builder.ConfigureTestServices(services =>
        {
            foreach (var name in ClientsOfIdentity)
            {
                services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(handler);
            }
        });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Notifications", ConnectionString);
        builder.UseSetting("ConnectionStrings:RabbitMq", rabbitMq.ConnectionString);
        builder.UseSetting("ConnectionStrings:Valkey", valkey.ConnectionString);
        builder.UseSetting("RabbitMq:Exchange", Bank.Exchange);
        builder.UseSetting("RateLimits:KeyPrefix", Bank.Exchange);
        builder.UseSetting("RateLimits:Enabled", "false");
        builder.UseSetting("MessageConsumers:Enabled", "false");
        builder.UseSetting("NotificationDelivery:Enabled", "false");
        builder.UseSetting("Cleanup:Enabled", "false");
        builder.UseSetting("Smtp:Host", mailpit.Host);
        builder.UseSetting("Smtp:Port", mailpit.SmtpPort.ToString(CultureInfo.InvariantCulture));
        builder.UseSetting("Smtp:Security", "None");

        // No signing key: the service checks tokens with the keys the bank publishes.
        builder.UseSetting("Jwt:JwksUrl", new Uri(Bank.Address, ".well-known/jwks.json").ToString());
        builder.UseSetting("Jwt:AllowHttpJwks", "true");
        builder.UseSetting("IdentityClient:BaseUrl", Bank.Address.ToString());
        builder.UseSetting("IdentityClient:AllowHttp", "true");
        builder.UseSetting("IdentityClient:ClientSecret", BankingApiFactory.ServiceSecret);
        SendToIdentityThrough(builder, Bank.CreateHandler);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await base.DisposeAsync();
        await ((IAsyncDisposable)Bank).DisposeAsync();
    }
}
