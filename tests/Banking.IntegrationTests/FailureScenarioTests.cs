using System.Net;
using System.Net.Http.Json;
using System.Text;
using Banking.Messaging.Operations;
using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Audit.Domain;
using Banking.Modules.Audit.Infrastructure;
using Banking.Modules.Audit.Infrastructure.Chain;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Banking.Modules.Identity.Infrastructure.Persistence;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Notifications.Domain;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Modules.Transfers.Contracts;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Banking.Modules.Transfers.Infrastructure.Recovery;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Banking.IntegrationTests;

/// <summary>
/// Phase 4 as a whole, when something goes wrong (4.8): a crash in the middle of a transfer, a broker that is down, a
/// poisoned message on the bus, a consumer whose database is gone. Each test follows the money from the HTTP request
/// through the outbox, the relay and the broker to both consumers, and checks that every party hears of it exactly once,
/// that nothing is lost, and that one broken part does not stop the others.
/// </summary>
public sealed class FailureScenarioTests(NotificationsServiceFactory service) : IClassFixture<NotificationsServiceFactory>, IAsyncLifetime
{
    private readonly BankingApiFactory _bank = service.Bank;

    private readonly BankingClient _ahmet = service.Bank.CreateBankingClient();

    // The same bank and service, databases and exchange, with consumers that retry after a millisecond instead of a
    // second: a message that always fails is dead-lettered within the test, not 15 seconds later.
    private WebApplicationFactory<Program> _auditConsumer = null!;

    private WebApplicationFactory<ServiceProgram> _notificationsConsumer = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _auditConsumer = _bank.WithWebHostBuilder(builder => builder.UseSetting("MessageConsumers:RetryDelay", "00:00:00.001"));
        _notificationsConsumer = service.WithWebHostBuilder(builder => builder.UseSetting("MessageConsumers:RetryDelay", "00:00:00.001"));

        // From here on the broker keeps the events of both consumers in their queues.
        await _notificationsConsumer.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>().DeclareAsync(Cancellation);
        await _auditConsumer.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>().DeclareAsync(Cancellation);
    }

    public async ValueTask DisposeAsync()
    {
        await _notificationsConsumer.DisposeAsync();
        await _auditConsumer.DisposeAsync();
    }

    [Fact]
    public async Task A_transfer_the_recovery_job_finishes_after_a_crash_reaches_everyone_once()
    {
        var source = await _ahmet.OpenAccountWithAsync(100m);
        var (_, ayse) = await _bank.CreateOtherCustomerAsync();
        var destination = await ayse.OpenAccountAsync();

        // The Ledger moves the money, then the request dies before the transfer is marked Completed (2.6).
        await using (var crashing = _bank.WithWebHostBuilder(builder => builder.ConfigureTestServices(CrashingLedger.Install)))
        {
            var crashingClient = new BankingClient(crashing.CreateClient(), _ahmet.Teller);
            using var crashed = await crashingClient.TransferAsync(source.Id, destination.Id, 30m);
            crashed.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        }

        // The Ledger has already announced the debit and the credit; the transfer itself is stuck and says nothing yet.
        var transferId = await StuckTransferAsync(source.Id);
        await DeliverAsync();
        (await AuditAsync(record => record.Subject == AuditSubject.Transfer(transferId))).ShouldBeEmpty();

        // The recovery job finishes it: the Ledger's key returns the posting it already made, moves no money and
        // announces nothing again. A second round finds nothing to do.
        (await RecoverAsync()).ShouldBe(1);
        (await RecoverAsync()).ShouldBe(0);
        await DeliverAsync();

        (await _ahmet.BalanceAsync(source.Id)).ShouldBe(70m);
        (await TextsAboutAsync(_ahmet, source.Id)).ShouldBe(
        [
            $"{Notification.Mask(source.Id)} ile biten hesabınızdan 30,00 TRY çıktı.",
            $"{Notification.Mask(source.Id)} ile biten hesabınıza 100,00 TRY geldi.",
        ]);
        (await TextsAboutAsync(ayse, destination.Id)).ShouldBe(
        [
            $"{Notification.Mask(destination.Id)} ile biten hesabınıza 30,00 TRY geldi.",
        ]);

        (await AuditAsync(record => record.Subject == AuditSubject.Transfer(transferId)))
            .ShouldHaveSingleItem().EventType.ShouldBe(TransferCompleted.EventType);
        (await AuditAsync(record => record.Subject == AuditSubject.Account(source.Id) && record.EventType == AccountDebited.EventType))
            .ShouldHaveSingleItem();
        (await AuditAsync(record => record.Subject == AuditSubject.Account(destination.Id) && record.EventType == AccountCredited.EventType))
            .ShouldHaveSingleItem();
        (await VerifyAuditAsync()).IsIntact.ShouldBeTrue();
    }

    [Fact]
    public async Task While_the_broker_is_down_the_bank_keeps_working_and_nothing_is_lost()
    {
        var source = await _ahmet.OpenAccountWithAsync(100m);
        var (_, ayse) = await _bank.CreateOtherCustomerAsync();
        var destination = await ayse.OpenAccountAsync();
        await DeliverAsync();

        // Nothing listens on port 1. The request does not need the broker: the money moves, the events wait in the outbox.
        await using (var offline = _bank.WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:RabbitMq", "amqp://banking:banking@127.0.0.1:1/")))
        {
            var offlineClient = new BankingClient(offline.CreateClient(), _ahmet.Teller);
            using var transferred = await offlineClient.TransferAsync(source.Id, destination.Id, 40m);
            transferred.StatusCode.ShouldBe(HttpStatusCode.Created);

            await Should.ThrowAsync<Exception>(() => RelayAsync<TransfersDbContext>(offline));
            await Should.ThrowAsync<Exception>(() => RelayAsync<LedgerDbContext>(offline));
        }

        (await _ahmet.BalanceAsync(source.Id)).ShouldBe(60m);
        (await WaitingAsync<TransfersDbContext>()).ShouldBe(1);
        (await WaitingAsync<LedgerDbContext>()).ShouldBe(2);

        // The broker is back: the same relays publish what waited, and both consumers hear all of it.
        await DeliverAsync();

        (await WaitingAsync<TransfersDbContext>()).ShouldBe(0);
        (await WaitingAsync<LedgerDbContext>()).ShouldBe(0);
        (await TextsAboutAsync(ayse, destination.Id)).ShouldBe(
        [
            $"{Notification.Mask(destination.Id)} ile biten hesabınıza 40,00 TRY geldi.",
        ]);
        (await AuditAsync(record => record.Subject == AuditSubject.Account(source.Id) && record.EventType == AccountDebited.EventType))
            .ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_poisoned_message_on_the_bus_is_set_aside_and_everything_around_it_flows()
    {
        var account = await _ahmet.OpenAccountAsync();
        using (var before = await _ahmet.DepositAsync(account.Id, 10m))
        {
            before.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await RelayAllAsync();

        // Something that is not JSON, published under a type both consumers listen to, between two real deposits.
        var poison = Guid.CreateVersion7();
        await BrokerProbe.PublishAsync(_bank.RabbitMqConnectionString, _bank.Exchange, AccountCredited.EventType, "{not json", poison.ToString());

        using (var after = await _ahmet.DepositAsync(account.Id, 20m))
        {
            after.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await DeliverAsync();

        // Both deposits reached both consumers; the poison was tried once by each and put aside, not five times.
        (await TextsAboutAsync(_ahmet, account.Id)).ShouldBe(
        [
            $"{Notification.Mask(account.Id)} ile biten hesabınıza 20,00 TRY geldi.",
            $"{Notification.Mask(account.Id)} ile biten hesabınıza 10,00 TRY geldi.",
        ]);
        (await AuditAsync(record => record.Subject == AuditSubject.Account(account.Id) && record.EventType == CashDeposited.EventType)).Count.ShouldBe(2);
        (await AuditAsync(record => record.MessageId == poison)).ShouldBeEmpty();

        foreach (var consumer in new[] { NotificationsModule.ConsumerName, AuditModule.ConsumerName })
        {
            var dead = (await DeadLettersAsync(consumer, poison)).ShouldHaveSingleItem();
            Header(dead, "x-first-death-reason").ShouldBe("rejected");
            Encoding.UTF8.GetString(dead.Body.Span).ShouldBe("{not json");
        }
    }

    [Fact]
    public async Task When_one_consumer_is_down_the_other_carries_on_and_the_message_is_kept()
    {
        var account = await _ahmet.OpenAccountAsync();
        await DeliverAsync();

        // Notifications loses its table, as if its database were broken; Audit's is fine.
        await NotificationsTableAsync("ALTER TABLE notifications.notifications RENAME TO notifications_gone");
        try
        {
            using var deposited = await _ahmet.DepositAsync(account.Id, 250m);
            deposited.StatusCode.ShouldBe(HttpStatusCode.OK);
            await DeliverAsync();
        }
        finally
        {
            await NotificationsTableAsync("ALTER TABLE notifications.notifications_gone RENAME TO notifications");
        }

        // Audit recorded the deposit as if nothing had happened: its queue is its own.
        (await AuditAsync(record => record.Subject == AuditSubject.Account(account.Id) && record.EventType == CashDeposited.EventType))
            .ShouldHaveSingleItem();

        // Notifications tried five times, then the queue set the message aside. Not told, but not lost: it waits for a person.
        (await TextsAboutAsync(_ahmet, account.Id)).ShouldBeEmpty();
        var credited = await LedgerMessageAsync(AccountCredited.EventType, account.Id);

        // Back on its feet, the consumer takes the next event as usual: one broken message did not stop it for good.
        using (var again = await _ahmet.DepositAsync(account.Id, 5m))
        {
            again.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await DeliverAsync();
        (await TextsAboutAsync(_ahmet, account.Id)).ShouldBe([$"{Notification.Mask(account.Id)} ile biten hesabınıza 5,00 TRY geldi."]);

        // The person (5.8): the cause is fixed, the dead letter goes back to Notifications alone, and the customer is told
        // about the deposit after all. Audit, which had it all along, does not get it a second time.
        await using (var connection = await new ConnectionFactory { Uri = new Uri(_bank.RabbitMqConnectionString) }.CreateConnectionAsync(Cancellation))
        {
            (await DeadLetterReplay.ReplayAsync(connection, _bank.Exchange, NotificationsModule.ConsumerName, credited, Cancellation)).ShouldBe(1);
        }

        await DeliverAsync();
        // Newest first: the deposit of 250 is told last, after the one of 5.
        (await TextsAboutAsync(_ahmet, account.Id)).ShouldBe(
        [
            $"{Notification.Mask(account.Id)} ile biten hesabınıza 250,00 TRY geldi.",
            $"{Notification.Mask(account.Id)} ile biten hesabınıza 5,00 TRY geldi.",
        ]);
        (await AuditAsync(record => record.Subject == AuditSubject.Account(account.Id) && record.EventType == CashDeposited.EventType)).Count.ShouldBe(2);
    }

    /// <summary>Publishes what every module's outbox holds, then lets both consumers take everything waiting for them.</summary>
    private async Task DeliverAsync()
    {
        await RelayAllAsync();

        var notifications = _notificationsConsumer.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
        while (await notifications.ConsumeOnceAsync(Cancellation))
        {
        }

        var audit = _auditConsumer.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>();
        while (await audit.ConsumeOnceAsync(Cancellation))
        {
        }
    }

    private async Task RelayAllAsync()
    {
        await RelayAsync<LedgerDbContext>(_bank);
        await RelayAsync<TransfersDbContext>(_bank);
        await RelayAsync<IdentityModuleDbContext>(_bank);
    }

    private static async Task RelayAsync<TContext>(WebApplicationFactory<Program> host)
        where TContext : DbContext
    {
        int published;
        do
        {
            await using var scope = host.Services.CreateAsyncScope();
            published = await scope.ServiceProvider.GetRequiredService<OutboxRelay<TContext>>().RunOnceAsync(Cancellation);
        }
        while (published > 0);
    }

    private async Task<int> WaitingAsync<TContext>()
        where TContext : DbContext
    {
        await using var scope = _bank.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TContext>().Set<OutboxMessage>()
            .CountAsync(message => message.PublishedAt == null, Cancellation);
    }

    private async Task<Guid> StuckTransferAsync(Guid sourceAccountId)
    {
        await using var scope = _bank.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TransfersDbContext>();

        // Old enough for the recovery job, which leaves young transfers to the request still working on them.
        await db.Database.ExecuteSqlAsync(
            $"UPDATE transfers.transfers SET created_at = now() - interval '1 hour' WHERE source_account_id = {sourceAccountId}",
            Cancellation);
        return await db.Transfers.Where(transfer => transfer.SourceAccountId == sourceAccountId).Select(transfer => transfer.Id.Value).SingleAsync(Cancellation);
    }

    private async Task<int> RecoverAsync()
    {
        await using var scope = _bank.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<StuckTransferRecovery>().RunOnceAsync(Cancellation);
    }

    private async Task<Guid> LedgerMessageAsync(string type, Guid accountId)
    {
        await using var scope = _bank.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database
            .SqlQuery<Guid>($"SELECT id AS \"Value\" FROM ledger.outbox WHERE type = {type} AND payload ->> 'accountId' = {accountId.ToString()}")
            .SingleAsync(Cancellation);
    }

    /// <summary>As the owner of the table: the application role may not rename it.</summary>
    private Task NotificationsTableAsync(string sql) => service.AsOwnerAsync(sql);

    private async Task<List<AuditRecord>> AuditAsync(System.Linq.Expressions.Expression<Func<AuditRecord, bool>> which)
    {
        await using var scope = _bank.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Records.AsNoTracking().Where(which).ToListAsync(Cancellation);
    }

    private async Task<AuditChainReport> VerifyAuditAsync()
    {
        await using var scope = _bank.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AuditChainVerifier>().VerifyAsync(Cancellation);
    }

    private async Task<List<BasicGetResult>> DeadLettersAsync(string consumer, Guid messageId)
    {
        var queue = RabbitMqTopology.DeadLetterQueueName(RabbitMqTopology.QueueName(_bank.Exchange, consumer));
        await using var dead = await BrokerProbe.ReadQueueAsync(_bank.RabbitMqConnectionString, _bank.Exchange, queue);
        var taken = await dead.DrainUntilAsync(messages => messages.Any(message => message.BasicProperties.MessageId == messageId.ToString()));
        return [.. taken.Where(message => message.BasicProperties.MessageId == messageId.ToString())];
    }

    private static string? Header(BasicGetResult message, string key) =>
        message.BasicProperties.Headers?.TryGetValue(key, out var value) == true
            ? value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : value?.ToString()
            : null;

    /// <summary>The texts of the caller's notifications about one account, newest first.</summary>
    private async Task<List<string>> TextsAboutAsync(BankingClient customer, Guid accountId)
    {
        using var client = service.CreateClientOf(customer);
        var list = await client.GetFromJsonAsync<NotificationListDto>(new Uri("/notifications?limit=100", UriKind.Relative), Cancellation);
        return [.. list!.Items.Select(notification => notification.Text).Where(text => text.StartsWith(Notification.Mask(accountId), StringComparison.Ordinal))];
    }
}
