using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Banking.IntegrationTests;

/// <summary>
/// The real gateway (6.5) in front of the real API and the real Notifications service, each listening on a port of its
/// own. Elsewhere the hosts run in memory; here the network is the subject: which address a request comes from, which
/// headers cross, what happens when nobody answers.
/// </summary>
public sealed class GatewayFactory(PostgresFixture postgres, RabbitMqFixture rabbitMq, ValkeyFixture valkey, MailpitFixture mailpit)
    : WebApplicationFactory<GatewayProgram>, IAsyncLifetime
{
    public NotificationsServiceFactory Notifications { get; } = new(postgres, rabbitMq, valkey, mailpit);

    public BankingApiFactory Bank => Notifications.Bank;

    public async ValueTask InitializeAsync()
    {
        Bank.ListenOnAPort();
        await Notifications.InitializeAsync();
        Notifications.UseKestrel(0);
        Notifications.StartServer();
        UseKestrel(0);
        StartServer();
    }

    /// <summary>A client of the gateway that sends the same token as a client of the bank.</summary>
    public HttpClient CreateClientOf(BankingClient customer)
    {
        ArgumentNullException.ThrowIfNull(customer);
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = customer.Http.DefaultRequestHeaders.Authorization;
        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Upstreams:Bank", Bank.Address.ToString());
        builder.UseSetting("Upstreams:Notifications", Notifications.ClientOptions.BaseAddress.ToString());
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await base.DisposeAsync();
        await ((IAsyncDisposable)Notifications).DisposeAsync();
    }
}
