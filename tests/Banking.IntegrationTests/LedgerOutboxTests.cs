using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Banking.Messaging.Outbox;
using Banking.Modules.Ledger.Application.Abstractions;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Domain;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Banking.IntegrationTests;

/// <summary>
/// The Ledger's events (4.4): an account opened, money in and out of a customer's account, and who paid cash in. Each
/// is written to ledger.outbox by the same save as the change it reports. Tests of a class run one at a time, and this
/// class has a database of its own.
/// </summary>
public sealed class LedgerOutboxTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private readonly BankingClient _client = api.CreateBankingClient();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Opening_an_account_announces_it_with_its_owner()
    {
        var account = await _client.OpenAccountAsync("USD");

        var message = (await MessagesAboutAsync(account.Id)).ShouldHaveSingleItem();
        message.Type.ShouldBe("ledger.account_opened.v1");
        Payload<AccountOpened>(message).ShouldBe(new AccountOpened(account.Id, api.CustomerId, "USD"));
    }

    [Fact]
    public async Task A_deposit_announces_the_credit_and_the_teller_who_paid_it_in()
    {
        var account = await _client.OpenAccountAsync();

        using var response = await _client.DepositAsync(account.Id, 250m);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var messages = await MessagesAboutAsync(account.Id);

        // Posting touched the account again; it is not a new account, and is not announced as one.
        messages.Select(message => message.Type)
            .ShouldBe(["ledger.account_opened.v1", "ledger.account_credited.v1", "ledger.cash_deposited.v1"], ignoreOrder: true);

        var credited = Payload<AccountCredited>(messages.Single(message => message.Type == AccountCredited.EventType));
        credited.ShouldBe(new AccountCredited(credited.JournalEntryId, credited.OperationId, account.Id, api.CustomerId, 250m, "TRY"));
        Payload<CashDeposited>(messages.Single(message => message.Type == CashDeposited.EventType))
            .ShouldBe(new CashDeposited(credited.JournalEntryId, credited.OperationId, account.Id, api.CustomerId, 250m, "TRY", TellerId()));

        // The operation id is the one the customer sees on the statement.
        (await _client.ListEntriesAsync(account.Id)).Items.ShouldHaveSingleItem().OperationId.ShouldBe(credited.OperationId);
    }

    [Fact]
    public async Task A_transfer_announces_the_debit_and_the_credit_under_the_transfer_id()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var (ayseId, ayseClient) = await api.CreateOtherCustomerAsync();
        var ayse = await ayseClient.OpenAccountAsync();

        using var response = await _client.TransferAsync(ahmet.Id, ayse.Id, 30m);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var transferId = (await response.Content.ReadFromJsonAsync<TransferDto>(Cancellation))!.Id;

        var debited = Payload<AccountDebited>((await MessagesAboutAsync(ahmet.Id, type: AccountDebited.EventType)).ShouldHaveSingleItem());
        var credited = Payload<AccountCredited>((await MessagesAboutAsync(ayse.Id, type: AccountCredited.EventType)).ShouldHaveSingleItem());

        debited.ShouldBe(new AccountDebited(debited.JournalEntryId, transferId, ahmet.Id, api.CustomerId, 30m, "TRY"));
        credited.ShouldBe(new AccountCredited(debited.JournalEntryId, transferId, ayse.Id, ayseId, 30m, "TRY"));
    }

    [Fact]
    public async Task The_bank_s_own_accounts_are_never_announced()
    {
        var account = await _client.OpenAccountAsync();
        using var response = await _client.DepositAsync(account.Id, 250m);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        // The deposit debited the bank's cash, and nobody is told.
        (await MessagesAboutAsync(BankAccounts.Cash(Currency.TRY).Value)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_rejected_transfer_announces_nothing()
    {
        var ahmet = await _client.OpenAccountWithAsync(10m);
        var ayse = await _client.OpenAccountAsync();
        var before = await CountMessagesAsync();

        using var response = await _client.TransferAsync(ahmet.Id, ayse.Id, 30m);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await CountMessagesAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task Posting_the_same_operation_again_announces_nothing_new()
    {
        var ahmet = await api.OpenAccountWithAsync(100m);
        var ayse = await api.OpenAccountWithAsync(0m);
        var operation = Guid.CreateVersion7();

        // The recovery job asks again for a transfer whose money already moved.
        (await api.TransferAsync(operation, ahmet, ayse, 30m)).Succeeded.ShouldBeTrue();
        (await api.TransferAsync(operation, ahmet, ayse, 30m)).Succeeded.ShouldBeTrue();

        (await MessagesAboutAsync(ahmet, type: AccountDebited.EventType)).ShouldHaveSingleItem();
        (await MessagesAboutAsync(ayse, type: AccountCredited.EventType)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task If_the_messages_cannot_be_stored_the_money_does_not_move()
    {
        var account = await api.OpenAccountWithAsync(0m);

        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LedgerDbContext>();
        var poster = scope.ServiceProvider.GetRequiredService<ILedgerPoster>();

        await db.Database.ExecuteSqlRawAsync(RefuseOutboxRows, Cancellation);
        try
        {
            await Should.ThrowAsync<DbUpdateException>(() => poster.PostAsync(CashDeposit(account, 250m), Cancellation));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(AcceptOutboxRows, CancellationToken.None);
        }

        // Stored apart, the customer would have the money and nobody would know who paid it in.
        (await api.BalanceAsync(account)).ShouldBe(0m);
        (await MessagesAboutAsync(account, except: AccountOpened.EventType)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_post_leaves_nothing_for_the_next_save_of_the_same_scope()
    {
        var account = await api.OpenAccountWithAsync(0m);

        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LedgerDbContext>();
        var poster = scope.ServiceProvider.GetRequiredService<ILedgerPoster>();

        await db.Database.ExecuteSqlRawAsync(RefuseOutboxRows, Cancellation);
        try
        {
            await Should.ThrowAsync<DbUpdateException>(() => poster.PostAsync(CashDeposit(account, 250m), Cancellation));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(AcceptOutboxRows, CancellationToken.None);
        }

        // The same unit of work saves something else afterwards. The money that never moved must not ride along.
        await scope.ServiceProvider.GetRequiredService<IAccountRepository>().AddAsync(Account.OpenCustomerAccount(LedgerTestData.Owner, Currency.TRY), Cancellation);

        (await MessagesAboutAsync(account, except: AccountOpened.EventType)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_relay_publishes_the_ledger_s_messages()
    {
        await using var probe = await BrokerProbe.ListenAsync(api.RabbitMqConnectionString, api.Exchange);
        var account = await _client.OpenAccountAsync();
        var waiting = (await MessagesAboutAsync(account.Id)).ShouldHaveSingleItem();

        await using (var scope = api.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OutboxRelay<LedgerDbContext>>().RunOnceAsync(Cancellation);
        }

        var received = (await probe.DrainAsync()).Where(message => message.BasicProperties.MessageId == waiting.Id.ToString()).ShouldHaveSingleItem();
        received.RoutingKey.ShouldBe("ledger.account_opened.v1");
        Encoding.UTF8.GetString(received.Body.Span).ShouldBe(waiting.Payload);
        (await MessagesAboutAsync(account.Id)).ShouldHaveSingleItem().PublishedAt.ShouldNotBeNull();
    }

    private const string RefuseOutboxRows = """
        CREATE FUNCTION ledger.refuse_outbox_row() RETURNS trigger LANGUAGE plpgsql AS
        $$ BEGIN RAISE EXCEPTION 'The outbox refuses this row (test).'; END $$;
        CREATE TRIGGER refuse_outbox_row BEFORE INSERT ON ledger.outbox
        FOR EACH ROW EXECUTE FUNCTION ledger.refuse_outbox_row();
        """;

    private const string AcceptOutboxRows = """
        DROP TRIGGER refuse_outbox_row ON ledger.outbox;
        DROP FUNCTION ledger.refuse_outbox_row();
        """;

    private JournalEntry CashDeposit(Guid account, decimal amount) =>
        JournalEntry.CashDeposit(Guid.CreateVersion7(), new AccountId(account), Money.Of(amount, Currency.TRY), TellerId());

    /// <summary>The seeded teller, as the deposit endpoint sees them: the subject of their access token.</summary>
    private Guid TellerId() => Guid.Parse(new JsonWebToken(_client.Teller.DefaultRequestHeaders.Authorization!.Parameter).Subject);

    private static T Payload<T>(OutboxMessage message)
        where T : class =>
        JsonSerializer.Deserialize<T>(message.Payload, JsonSerializerOptions.Web).ShouldNotBeNull();

    private async Task<List<OutboxMessage>> MessagesAboutAsync(Guid accountId, string? type = null, string? except = null)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LedgerDbContext>();
        var all = await db.Outbox.AsNoTracking().OrderBy(message => message.Id).ToListAsync(Cancellation);

        return
        [
            .. all.Where(message =>
                JsonDocument.Parse(message.Payload).RootElement.GetProperty("accountId").GetGuid() == accountId
                && (type is null || message.Type == type)
                && message.Type != except),
        ];
    }

    private async Task<int> CountMessagesAsync()
    {
        await using var scope = api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Outbox.CountAsync(Cancellation);
    }
}
