using System.Net;
using System.Net.Http.Json;
using Banking.Messaging.Inbox;
using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Audit.Domain;
using Banking.Modules.Audit.Infrastructure;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Identity.Infrastructure.Persistence;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Notifications.Domain;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Modules.Transfers.Contracts;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// The Audit module (4.6), end to end: an HTTP request changes something, the module's relay publishes the event to the
/// real broker, the Audit consumer takes it from its own queue and writes a record the database will not let anyone
/// change. The background loops are off; <see cref="DeliverAsync"/> runs one pass of each.
/// </summary>
public sealed class AuditTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>, IAsyncLifetime
{
    private readonly BankingClient _ahmet = api.CreateBankingClient();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private string DeadLetterQueue =>
        RabbitMqTopology.DeadLetterQueueName(RabbitMqTopology.QueueName(api.Exchange, AuditModule.ConsumerName));

    public async ValueTask InitializeAsync()
    {
        // From here on the broker keeps every event in Audit's queue, and the ones Notifications wants in its own.
        await api.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>().DeclareAsync(Cancellation);
        await api.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>().DeclareAsync(Cancellation);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task A_deposit_names_the_teller_who_paid_the_cash_in()
    {
        var teller = await TellerIdAsync();
        var account = await _ahmet.OpenAccountWithAsync(250m);
        await DeliverAsync();

        var records = await RecordsAsync(record => record.Subject == AuditSubject.Account(account.Id));

        records.Select(record => record.EventType).ShouldBe(
            [AccountOpened.EventType, AccountCredited.EventType, CashDeposited.EventType],
            ignoreOrder: true);

        var opened = records.Single(record => record.EventType == AccountOpened.EventType);
        opened.ActorId.ShouldBe(api.CustomerId);
        opened.UserId.ShouldBe(api.CustomerId);

        // The question phase 3 left open: who paid this money in? The teller did, into Ahmet's account.
        var deposited = records.Single(record => record.EventType == CashDeposited.EventType);
        deposited.ActorId.ShouldBe(teller);
        deposited.UserId.ShouldBe(api.CustomerId);
        deposited.Payload.ShouldContain(teller.ToString());

        // The posting itself does not say who caused it; the deposit next to it does.
        var credited = records.Single(record => record.EventType == AccountCredited.EventType);
        credited.ActorId.ShouldBeNull();
        credited.UserId.ShouldBe(api.CustomerId);
    }

    [Fact]
    public async Task A_transfer_is_recorded_with_who_asked_for_it_and_whose_accounts_it_moved()
    {
        var source = await _ahmet.OpenAccountWithAsync(100m);
        var (ayseId, ayse) = await api.CreateOtherCustomerAsync();
        var destination = await ayse.OpenAccountAsync();

        using var created = await _ahmet.TransferAsync(source.Id, destination.Id, 30m);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var transfer = (await created.Content.ReadFromJsonAsync<TransferDto>(Cancellation))!;
        await DeliverAsync();

        var completed = (await RecordsAsync(record => record.Subject == AuditSubject.Transfer(transfer.Id))).ShouldHaveSingleItem();
        completed.EventType.ShouldBe(TransferCompleted.EventType);
        completed.ActorId.ShouldBe(api.CustomerId);

        (await RecordsAsync(record => record.Subject == AuditSubject.Account(source.Id) && record.EventType == AccountDebited.EventType))
            .ShouldHaveSingleItem().UserId.ShouldBe(api.CustomerId);
        (await RecordsAsync(record => record.Subject == AuditSubject.Account(destination.Id) && record.EventType == AccountCredited.EventType))
            .ShouldHaveSingleItem().UserId.ShouldBe(ayseId);
    }

    [Fact]
    public async Task A_rejected_transfer_is_recorded_too()
    {
        var source = await _ahmet.OpenAccountWithAsync(10m);
        var destination = await _ahmet.OpenAccountAsync();

        using var refused = await _ahmet.TransferAsync(source.Id, destination.Id, 37m);
        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        await DeliverAsync();

        // No money moved, so the Ledger has nothing to say. Transfers does, and Audit keeps it.
        var failed = (await RecordsAsync(record => record.EventType == TransferFailed.EventType)).ShouldHaveSingleItem();
        failed.ActorId.ShouldBe(api.CustomerId);
        failed.Payload.ShouldContain("insufficient_funds");
    }

    [Fact]
    public async Task A_wrong_password_is_recorded_against_the_user_without_naming_who_typed_it()
    {
        var email = BankingApiFactory.NewEmail();
        var (userId, _) = await api.RegisterAndSignInAsync(email);
        using var anonymous = api.CreateAnonymousClient();
        using (var refused = await anonymous.PostAsJsonAsync("/auth/login", new { email, password = "Wrong-Horse-9" }, Cancellation))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        await DeliverAsync();

        var records = await RecordsAsync(record => record.UserId == userId);
        records.Select(record => record.EventType).ShouldBe(
            [UserRegistered.EventType, SignedIn.EventType, SignInFailed.EventType],
            ignoreOrder: true);
        records.Where(record => record.EventType != SignInFailed.EventType).ShouldAllBe(record => record.ActorId == userId);

        // Someone knew the address. Maybe the user, maybe not: the record says only whose account was tried.
        var failed = records.Single(record => record.EventType == SignInFailed.EventType);
        failed.ActorId.ShouldBeNull();
        failed.Payload.ShouldContain("auth.invalid_credentials");
    }

    [Fact]
    public async Task An_event_Audit_has_never_heard_of_is_recorded_as_it_came()
    {
        // A module that does not exist yet publishes an event nobody told Audit about.
        var outbox = OutboxMessage.Create("loyalty.points_earned.v1", new { userId = api.CustomerId, points = 50 });
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var ledger = scope.ServiceProvider.GetRequiredService<LedgerDbContext>();
            ledger.Set<OutboxMessage>().Add(outbox);
            await ledger.SaveChangesAsync(Cancellation);
        }

        await DeliverAsync();

        var record = (await RecordsAsync(record => record.MessageId == outbox.Id)).ShouldHaveSingleItem();
        record.EventType.ShouldBe("loyalty.points_earned.v1");
        record.Payload.ShouldContain("\"points\": 50");
        record.ActorId.ShouldBeNull();
        record.Subject.ShouldBeNull();

        // Recorded, not thrown away as unknown.
        await using var dead = await BrokerProbe.ReadQueueAsync(api.RabbitMqConnectionString, api.Exchange, DeadLetterQueue);
        (await dead.DrainAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_event_published_twice_is_recorded_once()
    {
        var account = await _ahmet.OpenAccountWithAsync(75m);
        await DeliverAsync();

        // The relay published, then "crashed" before marking the row: the next round publishes the same message again.
        await using (var scope = api.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database.ExecuteSqlAsync(
                $"UPDATE ledger.outbox SET published_at = NULL WHERE type = {CashDeposited.EventType} AND payload ->> 'accountId' = {account.Id.ToString()}",
                Cancellation);
        }

        await DeliverAsync();

        (await RecordsAsync(record => record.Subject == AuditSubject.Account(account.Id) && record.EventType == CashDeposited.EventType))
            .ShouldHaveSingleItem();
    }

    [Fact]
    public async Task The_time_of_a_record_is_when_it_happened_not_when_Audit_heard_of_it()
    {
        var account = await _ahmet.OpenAccountWithAsync(20m);
        DateTimeOffset happened;
        await using (var scope = api.Services.CreateAsyncScope())
        {
            happened = await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Set<OutboxMessage>()
                .Where(message => message.Type == CashDeposited.EventType)
                .OrderByDescending(message => message.Id)
                .Select(message => message.OccurredAt)
                .FirstAsync(Cancellation);
        }

        // Audit hears of it later, as it would after the broker or the consumer had been down for a while.
        await Task.Delay(TimeSpan.FromMilliseconds(50), Cancellation);
        await DeliverAsync();

        await using var audit = api.Services.CreateAsyncScope();
        var record = await audit.ServiceProvider.GetRequiredService<AuditDbContext>().Records
            .Where(record => record.Subject == AuditSubject.Account(account.Id) && record.EventType == CashDeposited.EventType)
            .Select(record => new { record.OccurredAt, RecordedAt = EF.Property<DateTimeOffset>(record, "RecordedAt") })
            .SingleAsync(Cancellation);

        // The header carries milliseconds; the outbox keeps microseconds.
        record.OccurredAt.ShouldNotBeNull().ShouldBe(happened, TimeSpan.FromMilliseconds(1));
        record.RecordedAt.ShouldBeGreaterThan(happened.AddMilliseconds(50));
    }

    [Theory]
    [InlineData("UPDATE audit.records SET actor_id = NULL")]
    [InlineData("DELETE FROM audit.records")]
    [InlineData("TRUNCATE audit.records")]
    public async Task A_record_cannot_be_changed_or_removed_not_even_with_SQL(string sql)
    {
        await _ahmet.OpenAccountWithAsync(5m);
        await DeliverAsync();
        var before = (await RecordsAsync(_ => true)).Count;
        before.ShouldBeGreaterThan(0);

        // The application may not even ask: on the records it has INSERT and SELECT, nothing else (5.6).
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database;
            var refused = await Should.ThrowAsync<PostgresException>(() => database.ExecuteSqlRawAsync(sql, Cancellation));
            refused.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
        }

        // The owner has the privilege, and the triggers stop it there (4.6): two locks, either one enough.
        var stopped = await Should.ThrowAsync<PostgresException>(() => api.AsOwnerAsync(sql));
        stopped.SqlState.ShouldBe(PostgresErrorCodes.RaiseException);
        stopped.MessageText.ShouldContain("append-only");

        (await RecordsAsync(_ => true)).Count.ShouldBe(before);
    }

    [Fact]
    public async Task Notifications_and_Audit_each_get_their_own_copy_of_an_event()
    {
        var account = await _ahmet.OpenAccountWithAsync(40m);
        await DeliverAsync();

        // One publish, two queues: neither consumer takes the message away from the other.
        var notifications = api.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
        while (await notifications.ConsumeOnceAsync(Cancellation))
        {
        }

        await using var scope = api.Services.CreateAsyncScope();
        var texts = await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Notifications
            .Where(notification => notification.UserId == api.CustomerId)
            .Select(notification => notification.Text)
            .ToListAsync(Cancellation);
        texts.ShouldContain($"{Notification.Mask(account.Id)} ile biten hesabınıza 40,00 TRY geldi.");
        (await RecordsAsync(record => record.Subject == AuditSubject.Account(account.Id) && record.EventType == AccountCredited.EventType))
            .ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("ledger.cash_deposited.v1", """{"accountId":"01937a2c-0000-7000-8000-000000000001","ownerId":"01937a2c-0000-7000-8000-000000000002","amount":5,"currency":"TRY"}""")]
    [InlineData("ledger.account_opened.v1", """{"accountId":"not a guid"}""")]
    [InlineData("ledger.account_credited.v1", "not json")]
    [InlineData("loyalty.points_earned.v1", "not json")]
    public async Task An_event_that_cannot_be_recorded_as_fact_is_not_retried(string type, string payload)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var inbox = scope.ServiceProvider.GetRequiredService<InboxProcessor<AuditDbContext>>();

        // A deposit without its teller, a contract that does not fit, text that is not JSON: straight to the dead letter
        // queue (4.3), where a person looks at it, instead of five tries.
        await Should.ThrowAsync<UnreadableMessageException>(() => inbox.ProcessAsync(new IncomingMessage(Guid.CreateVersion7(), type, payload), Cancellation));
    }

    /// <summary>Publishes what every module's outbox holds, then hands every waiting message to the Audit consumer.</summary>
    private async Task DeliverAsync()
    {
        await RelayAsync<LedgerDbContext>();
        await RelayAsync<TransfersDbContext>();
        await RelayAsync<IdentityModuleDbContext>();

        var consumer = api.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>();
        while (await consumer.ConsumeOnceAsync(Cancellation))
        {
        }
    }

    private async Task RelayAsync<TContext>()
        where TContext : DbContext
    {
        int published;
        do
        {
            await using var scope = api.Services.CreateAsyncScope();
            published = await scope.ServiceProvider.GetRequiredService<OutboxRelay<TContext>>().RunOnceAsync(Cancellation);
        }
        while (published > 0);
    }

    private async Task<List<AuditRecord>> RecordsAsync(System.Linq.Expressions.Expression<Func<AuditRecord, bool>> which)
    {
        await using var scope = api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Records.AsNoTracking().Where(which).ToListAsync(Cancellation);
    }

    private async Task<Guid> TellerIdAsync()
    {
        using var teller = api.CreateTellerClient();
        return (await teller.GetFromJsonAsync<MeDto>(new Uri("/me", UriKind.Relative), Cancellation))!.Id;
    }
}
