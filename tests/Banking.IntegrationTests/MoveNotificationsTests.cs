using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Notifications.Infrastructure.Delivery;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;

namespace Banking.IntegrationTests;

/// <summary>
/// Moving Notifications out of a bank that is running (6.4), step by step as docs/move-notifications.md says. What the
/// monolith was is played by the same module on the bank's own database; the queue, the bank and the script are real.
/// </summary>
public sealed class MoveNotificationsTests(NotificationsServiceFactory service, PostgresFixture postgres, MailpitFixture mailpit)
    : IClassFixture<NotificationsServiceFactory>, IAsyncLifetime
{
    private readonly BankingApiFactory _bank = service.Bank;

    /// <summary>The bank's database as it was before: with the notifications schema in it, owned by the bank's owner.</summary>
    private TestDatabase _before = null!;

    private TestDatabase _after = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _before = await postgres.CreateDatabaseAsync();
        await PostgresFixture.MigrateNotificationsAsync(_before.Owner);
        _after = await postgres.CreateEmptyNotificationsDatabaseAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Nothing_is_lost_told_twice_or_sent_twice_while_notifications_moves_to_its_own_process()
    {
        var address = $"mover.{Guid.NewGuid():N}@{MailpitFixture.TakenDomain}";
        var (_, token) = await _bank.RegisterAndSignInAsync(address);
        using var http = _bank.CreateAnonymousClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var customer = new BankingClient(http, _bank.CreateTellerClient());
        var account = await customer.OpenAccountAsync();

        // The monolith, at work: the first deposit is told and sent, the second told and not sent yet.
        await using (var monolith = On(_before))
        {
            await ConsumerOf(monolith).DeclareAsync(Cancellation);
            await DepositAsync(customer, account.Id, 10m);
            await ConsumeAllAsync(monolith);
            (await SendAsync(monolith)).ShouldBe(1);
            await DepositAsync(customer, account.Id, 20m);
            await ConsumeAllAsync(monolith);
        }

        // It stopped. The bank goes on without it, and the broker keeps what Notifications will want to know. The relay
        // also repeats the second deposit, as after a crash between publishing and marking.
        await ExecuteAsync(
            _bank.ConnectionString,
            $"UPDATE ledger.outbox SET published_at = NULL WHERE type = 'ledger.account_credited.v1' AND payload ->> 'accountId' = '{account.Id}' AND (payload ->> 'amount')::numeric = 20");
        await DepositAsync(customer, account.Id, 30m);
        (await WaitingInQueueAsync()).ShouldBe(2u);

        var (exitCode, output) = await postgres.MoveNotificationsAsync(NameOf(_before), NameOf(_after));
        exitCode.ShouldBe(0, output);
        output.ShouldContain("source: 2 notification(s), 2 inbox row(s)");
        output.ShouldContain("target: 2 notification(s), 2 inbox row(s)");

        // The service takes over: the same queue, where the monolith left off.
        await using var moved = On(_after);
        await ConsumeAllAsync(moved);
        (await WaitingInQueueAsync()).ShouldBe(0u);

        // Each deposit told once, the old ones too, in the order they happened.
        using var reader = moved.CreateClient();
        reader.DefaultRequestHeaders.Authorization = http.DefaultRequestHeaders.Authorization;
        var list = await reader.GetFromJsonAsync<NotificationListDto>("/notifications", Cancellation);
        list!.Items.Select(notification => notification.Text[^16..]).ShouldBe(["30,00 TRY geldi.", "20,00 TRY geldi.", "10,00 TRY geldi."]);

        // Each sent once: the one that was waiting and the new one now, the one already sent not again.
        (await SendAsync(moved)).ShouldBe(2);
        (await mailpit.SentToAsync(address)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task A_second_run_of_the_script_changes_nothing()
    {
        await InsertAsync(_before, "first");
        (await postgres.MoveNotificationsAsync(NameOf(_before), NameOf(_after))).ExitCode.ShouldBe(0);

        // By mistake, after the service started to write: what it has must survive.
        await InsertAsync(_after, "written by the service");
        await InsertAsync(_before, "second");
        var (exitCode, output) = await postgres.MoveNotificationsAsync(NameOf(_before), NameOf(_after));

        exitCode.ShouldNotBe(0);
        output.ShouldContain("already exists");
        (await TextsAsync(_after)).ShouldBe(["first", "written by the service"]);
    }

    [Fact]
    public async Task The_next_migration_finds_the_history_the_schema_came_with()
    {
        await InsertAsync(_before, "still here");
        (await postgres.MoveNotificationsAsync(NameOf(_before), NameOf(_after))).ExitCode.ShouldBe(0);

        // Without the history it would try to create the tables again, and fail.
        await PostgresFixture.MigrateNotificationsAsync(_after.Owner);

        (await TextsAsync(_after)).ShouldBe(["still here"]);
    }

    private WebApplicationFactory<ServiceProgram> On(TestDatabase database) =>
        service.WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:Notifications", database.App));

    private static RabbitMqConsumer<NotificationsDbContext> ConsumerOf(WebApplicationFactory<ServiceProgram> host) =>
        host.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();

    private static async Task ConsumeAllAsync(WebApplicationFactory<ServiceProgram> host)
    {
        while (await ConsumerOf(host).ConsumeOnceAsync(Cancellation))
        {
        }
    }

    private static async Task<int> SendAsync(WebApplicationFactory<ServiceProgram> host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NotificationDelivery>().RunOnceAsync(Cancellation);
    }

    /// <summary>Cash paid in, and announced: the event is in the broker when this returns.</summary>
    private async Task DepositAsync(BankingClient customer, Guid accountId, decimal amount)
    {
        using (var deposited = await customer.DepositAsync(accountId, amount))
        {
            deposited.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await using var scope = _bank.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxRelay<LedgerDbContext>>().RunOnceAsync(Cancellation);
    }

    private async Task<uint> WaitingInQueueAsync()
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(_bank.RabbitMqConnectionString) }.CreateConnectionAsync(Cancellation);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Cancellation);
        return await channel.MessageCountAsync(RabbitMqTopology.QueueName(_bank.Exchange, NotificationsModule.ConsumerName), Cancellation);
    }

    private static string NameOf(TestDatabase database) => new NpgsqlConnectionStringBuilder(database.App).Database!;

    private static Task InsertAsync(TestDatabase database, string text) => ExecuteAsync(
        database.App,
        $"INSERT INTO notifications.notifications (id, user_id, kind, text, message_id) VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', 'MoneyIn', '{text}', '{Guid.NewGuid()}')");

    private static async Task<List<string>> TextsAsync(TestDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.App);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand("SELECT text FROM notifications.notifications ORDER BY position", connection);
        await using var reader = await command.ExecuteReaderAsync(Cancellation);
        var texts = new List<string>();
        while (await reader.ReadAsync(Cancellation))
        {
            texts.Add(reader.GetString(0));
        }

        return texts;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Cancellation);
    }
}
