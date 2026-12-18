using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Notifications.Application.Abstractions;
using Banking.Modules.Notifications.Domain;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Notifications.Infrastructure.Delivery;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;
using static Banking.IntegrationTests.Network;

namespace Banking.IntegrationTests;

/// <summary>
/// Phase 6 as a whole, when something goes wrong (6.9). The bank is now two processes behind a gateway, and each can be
/// down while the other runs. These tests go through the real gateway, over real sockets, to the e-mail in Mailpit, and
/// check that neither process waits for the other, that nothing is lost while one is down, and that nobody is told twice
/// once it is back. The third case of the phase, moving Notifications without losing a message, is
/// <see cref="MoveNotificationsTests"/>.
/// </summary>
public sealed class ExtractionFailureScenarioTests(GatewayFactory gateway, MailpitFixture mailpit) : IClassFixture<GatewayFactory>, IAsyncLifetime
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private BankingApiFactory Bank => gateway.Bank;

    private NotificationsServiceFactory Service => gateway.Notifications;

    public async ValueTask InitializeAsync()
    {
        // From here on the broker keeps what the service wants to know, whether or not it is running. Nothing is left
        // over from the class's other test.
        await Service.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>().DeclareAsync(Cancellation);
        await ConsumeAllAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task While_the_notifications_service_is_down_money_still_moves_and_everyone_is_told_once_when_it_is_back()
    {
        var (_, ahmetAddress, ahmetToken) = await RegisterAsync("ahmet");
        var (_, ayseAddress, ayseToken) = await RegisterAsync("ayse");

        // The gateway finds nobody where the service should be.
        await using var front = Started(gateway.WithWebHostBuilder(builder => builder.UseSetting("Upstreams:Notifications", Unused())));
        var ahmet = Through(front, ahmetToken);
        var ayse = Through(front, ayseToken);

        // The bank does not need it: accounts are opened, cash is paid in, money moves.
        var source = await ahmet.OpenAccountWithAsync(100m);
        var destination = await ayse.OpenAccountAsync();
        using (var transferred = await ahmet.TransferAsync(source.Id, destination.Id, 30m))
        {
            transferred.StatusCode.ShouldBe(HttpStatusCode.Created);
            (await transferred.Content.ReadFromJsonAsync<TransferDto>(Cancellation))!.Status.ShouldBe("Completed");
        }

        (await ahmet.BalanceAsync(source.Id)).ShouldBe(70m);

        // Only what the service answers is missing, in the bank's own error format.
        using (var down = await ahmet.Http.GetAsync("/notifications", Cancellation))
        {
            down.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        }

        // What the service will want to know waits in its queue: the deposit, the debit and the credit.
        await RelayAsync();
        (await WaitingInQueueAsync()).ShouldBe(3u);

        // It is back, and takes what waited.
        await ConsumeAllAsync();
        (await WaitingInQueueAsync()).ShouldBe(0u);
        (await SendAsync()).ShouldBe(3);

        (await TextsAsync(gateway, ahmetToken)).ShouldBe(
        [
            $"{Notification.Mask(source.Id)} ile biten hesabınızdan 30,00 TRY çıktı.",
            $"{Notification.Mask(source.Id)} ile biten hesabınıza 100,00 TRY geldi.",
        ]);
        (await TextsAsync(gateway, ayseToken)).ShouldBe([$"{Notification.Mask(destination.Id)} ile biten hesabınıza 30,00 TRY geldi."]);
        (await mailpit.SentToAsync(ahmetAddress)).Count.ShouldBe(2);
        (await mailpit.SentToAsync(ayseAddress)).ShouldHaveSingleItem();

        // The relay repeats the debit, as after a crash between publishing and marking: the service knows it already.
        await SqlAsync(
            Bank.ConnectionString,
            $"UPDATE ledger.outbox SET published_at = NULL WHERE type = '{AccountDebited.EventType}' AND payload ->> 'accountId' = '{source.Id}'");
        await RelayAsync();
        await ConsumeAllAsync();
        (await SendAsync()).ShouldBe(0);
        (await TextsAsync(gateway, ahmetToken)).Count.ShouldBe(2);
        (await mailpit.SentToAsync(ahmetAddress)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task While_the_bank_is_down_customers_still_read_their_notifications_and_the_e_mails_wait_for_it()
    {
        var (userId, address, token) = await RegisterAsync("zeynep");
        var zeynep = Through(gateway, token);
        var account = await zeynep.OpenAccountWithAsync(50m);
        await RelayAsync();
        await ConsumeAllAsync();

        // A service whose line to the bank can be pulled out, and a gateway in front of it.
        var cable = new Cable();
        await using var service = Started(Service.WithWebHostBuilder(builder =>
            NotificationsServiceFactory.SendToIdentityThrough(builder, cable.CreateHandler)));
        await using var front = Started(gateway.WithWebHostBuilder(builder =>
            builder.UseSetting("Upstreams:Notifications", service.ClientOptions.BaseAddress.ToString())));
        var told = $"{Notification.Mask(account.Id)} ile biten hesabınıza 50,00 TRY geldi.";
        (await TextsAsync(front, token)).ShouldBe([told]);

        // The bank goes down. Nothing that needs it works, through the gateway or from the service.
        cable.PluggedIn = false;
        await using (var bankDown = Started(gateway.WithWebHostBuilder(builder => builder
            .UseSetting("Upstreams:Bank", Unused())
            .UseSetting("Upstreams:Notifications", service.ClientOptions.BaseAddress.ToString()))))
        {
            using var accounts = await Through(bankDown, token).Http.GetAsync("/accounts", Cancellation);
            accounts.StatusCode.ShouldBe(HttpStatusCode.BadGateway);

            // The service checks the customer's token with the keys it read before: it still answers.
            (await TextsAsync(bankDown, token)).ShouldBe([told]);
        }

        // It cannot learn the address, so nothing is sent; and as that is nobody's fault, no attempt is counted.
        for (var round = 0; round < 3; round++)
        {
            await Should.ThrowAsync<DeliveryUnavailableException>(() => SendAsync(service));
        }

        var waiting = await NotificationOfAsync(userId);
        (waiting.DeliveredAt, waiting.DeliveryAttempts, waiting.DeliveryError).ShouldBe((null, 0, null));
        (await mailpit.SentToAsync(address)).ShouldBeEmpty();

        // The bank is back: the e-mail goes out, once.
        cable.PluggedIn = true;
        (await SendAsync(service)).ShouldBe(1);
        (await SendAsync(service)).ShouldBe(0);
        (await mailpit.SentToAsync(address)).ShouldHaveSingleItem();
        (await NotificationOfAsync(userId)).DeliveredAt.ShouldNotBeNull();
    }

    /// <summary>A customer at an address Mailpit takes, signed in.</summary>
    private async Task<(Guid UserId, string Address, AuthenticationHeaderValue Token)> RegisterAsync(string name)
    {
        var address = $"{name}.{Guid.NewGuid():N}@{MailpitFixture.TakenDomain}";
        var (userId, token) = await Bank.RegisterAndSignInAsync(address);
        return (userId, address, new AuthenticationHeaderValue("Bearer", token));
    }

    /// <summary>A customer, and the teller who pays cash in, both talking to <paramref name="front"/>.</summary>
    private BankingClient Through<T>(WebApplicationFactory<T> front, AuthenticationHeaderValue token)
        where T : class
    {
        var customer = front.CreateClient();
        customer.DefaultRequestHeaders.Authorization = token;
        var teller = front.CreateClient();
        using (var bankTeller = Bank.CreateTellerClient())
        {
            teller.DefaultRequestHeaders.Authorization = bankTeller.DefaultRequestHeaders.Authorization;
        }

        return new BankingClient(customer, teller);
    }

    /// <summary>The texts of the caller's notifications, newest first, as <paramref name="front"/> answers them.</summary>
    private static async Task<List<string>> TextsAsync<T>(WebApplicationFactory<T> front, AuthenticationHeaderValue token)
        where T : class
    {
        using var client = front.CreateClient();
        client.DefaultRequestHeaders.Authorization = token;
        var list = await client.GetFromJsonAsync<NotificationListDto>(new Uri("/notifications?limit=100", UriKind.Relative), Cancellation);
        return [.. list!.Items.Select(notification => notification.Text)];
    }

    /// <summary>Publishes what the Ledger's and the Transfers module's outboxes hold.</summary>
    private async Task RelayAsync()
    {
        await RelayAsync<LedgerDbContext>();
        await RelayAsync<TransfersDbContext>();
    }

    private async Task RelayAsync<TContext>()
        where TContext : DbContext
    {
        int published;
        do
        {
            await using var scope = Bank.Services.CreateAsyncScope();
            published = await scope.ServiceProvider.GetRequiredService<OutboxRelay<TContext>>().RunOnceAsync(Cancellation);
        }
        while (published > 0);
    }

    private async Task ConsumeAllAsync()
    {
        var consumer = Service.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
        while (await consumer.ConsumeOnceAsync(Cancellation))
        {
        }
    }

    private Task<int> SendAsync() => SendAsync(Service);

    private static async Task<int> SendAsync(WebApplicationFactory<ServiceProgram> host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NotificationDelivery>().RunOnceAsync(Cancellation);
    }

    /// <summary>The user's one notification, as the service's database has it.</summary>
    private async Task<Notification> NotificationOfAsync(Guid userId)
    {
        await using var scope = Service.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Notifications.AsNoTracking()
            .SingleAsync(notification => notification.UserId == userId, Cancellation);
    }

    private async Task<uint> WaitingInQueueAsync()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(Bank.RabbitMqConnectionString) }.CreateConnectionAsync(Cancellation);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Cancellation);
        return await channel.MessageCountAsync(RabbitMqTopology.QueueName(Bank.Exchange, NotificationsModule.ConsumerName), Cancellation);
    }

    private static async Task SqlAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Cancellation);
    }
}
