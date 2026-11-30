using System.Net;
using System.Net.Http.Json;
using Banking.Messaging.Inbox;
using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Identity.Infrastructure.Persistence;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Notifications.Domain;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.IntegrationTests;

public sealed record NotificationDto(Guid Id, string Kind, string Text, DateTimeOffset CreatedAt);

public sealed record NotificationListDto(NotificationDto[] Items, string? NextCursor);

/// <summary>
/// The Notifications module (4.5), end to end: an HTTP request changes something, the module's relay publishes the
/// event to the real broker, the Notifications consumer takes it from its own queue, and the user reads the notification
/// over HTTP. The background loops are off; <see cref="DeliverAsync"/> runs one pass of each.
/// </summary>
public sealed class NotificationsTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>, IAsyncLifetime
{
    private readonly BankingClient _ahmet = api.CreateBankingClient();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private string DeadLetterQueue =>
        RabbitMqTopology.DeadLetterQueueName(RabbitMqTopology.QueueName(api.Exchange, NotificationsModule.ConsumerName));

    public async ValueTask InitializeAsync() =>
        // From here on the broker keeps every event the module listens to in its queue.
        await api.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>().DeclareAsync(Cancellation);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task A_transfer_tells_the_sender_and_the_recipient()
    {
        var source = await _ahmet.OpenAccountWithAsync(100m);
        var (_, ayse) = await api.CreateOtherCustomerAsync();
        var destination = await ayse.OpenAccountAsync();

        using var created = await _ahmet.TransferAsync(source.Id, destination.Id, 30m);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        await DeliverAsync();

        (await TextsAboutAsync(_ahmet.Http, source.Id)).ShouldBe(
        [
            $"{Notification.Mask(source.Id)} ile biten hesabınızdan 30,00 TRY çıktı.",
            $"{Notification.Mask(source.Id)} ile biten hesabınıza 100,00 TRY geldi.",
        ]);
        (await ListAsync(ayse.Http)).Items.Select(notification => notification.Text).ShouldBe(
        [
            $"{Notification.Mask(destination.Id)} ile biten hesabınıza 30,00 TRY geldi.",
        ]);
    }

    [Fact]
    public async Task A_deposit_is_told_once_although_the_Ledger_announces_it_twice()
    {
        var account = await _ahmet.OpenAccountAsync();

        using var deposited = await _ahmet.DepositAsync(account.Id, 250m);
        deposited.StatusCode.ShouldBe(HttpStatusCode.OK);
        await DeliverAsync();

        // AccountCredited and CashDeposited: the queue is bound only to the first. AccountOpened is not told either.
        (await TextsAboutAsync(_ahmet.Http, account.Id)).ShouldBe([$"{Notification.Mask(account.Id)} ile biten hesabınıza 250,00 TRY geldi."]);

        // Not taken and thrown away either: an event the module does not need never reaches its queue.
        await using var dead = await BrokerProbe.ReadQueueAsync(api.RabbitMqConnectionString, api.Exchange, DeadLetterQueue);
        (await dead.DrainAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_rejected_transfer_tells_the_sender_why()
    {
        var source = await _ahmet.OpenAccountWithAsync(10m);
        var destination = await _ahmet.OpenAccountAsync();

        using var refused = await _ahmet.TransferAsync(source.Id, destination.Id, 37m);
        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        await DeliverAsync();

        var failed = (await ListAsync(_ahmet.Http)).Items.Where(notification => notification.Kind == "TransferFailed").Select(notification => notification.Text);
        failed.ShouldContain("37,00 TRY tutarındaki transferiniz gerçekleşmedi: bakiyeniz yetersiz.");
    }

    [Fact]
    public async Task A_reused_refresh_token_tells_the_user_a_session_was_closed()
    {
        using var anonymous = api.CreateAnonymousClient();
        var email = BankingApiFactory.NewEmail();
        using (var registered = await anonymous.PostAsJsonAsync("/auth/register", new { email, password = BankingApiFactory.Password }, Cancellation))
        {
            registered.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        var login = await SignInAsync(anonymous, email);
        using (var refreshed = await anonymous.PostAsJsonAsync("/auth/refresh", new { refreshToken = login.RefreshToken }, Cancellation))
        {
            refreshed.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (var reused = await anonymous.PostAsJsonAsync("/auth/refresh", new { refreshToken = login.RefreshToken }, Cancellation))
        {
            reused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        await DeliverAsync();

        // The access token outlives the session for its few minutes; the user reads the notification with it.
        using var user = api.CreateAnonymousClient();
        user.DefaultRequestHeaders.Authorization = new("Bearer", login.AccessToken);
        (await ListAsync(user)).Items.ShouldHaveSingleItem().Kind.ShouldBe("SessionRevoked");
    }

    [Fact]
    public async Task An_event_published_twice_is_told_once()
    {
        var account = await _ahmet.OpenAccountWithAsync(75m);
        await DeliverAsync();

        // The relay published, then "crashed" before marking the row: the next round publishes the same message again.
        await using (var scope = api.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database.ExecuteSqlAsync(
                $"UPDATE ledger.outbox SET published_at = NULL WHERE type = {AccountCredited.EventType} AND payload ->> 'accountId' = {account.Id.ToString()}",
                Cancellation);
        }

        await DeliverAsync();

        (await TextsAboutAsync(_ahmet.Http, account.Id)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task The_list_holds_only_the_caller_s_own_newest_first_a_page_at_a_time()
    {
        var (_, ayse) = await api.CreateOtherCustomerAsync();
        var account = await ayse.OpenAccountAsync();
        foreach (var amount in new[] { 1m, 2m, 3m })
        {
            using var deposited = await ayse.DepositAsync(account.Id, amount);
            deposited.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await DeliverAsync();

        var first = await ListAsync(ayse.Http, limit: 2);
        first.Items.Select(notification => notification.Text).ShouldBe(
        [
            $"{Notification.Mask(account.Id)} ile biten hesabınıza 3,00 TRY geldi.",
            $"{Notification.Mask(account.Id)} ile biten hesabınıza 2,00 TRY geldi.",
        ]);
        var second = await ListAsync(ayse.Http, limit: 2, after: first.NextCursor.ShouldNotBeNull());
        second.Items.ShouldHaveSingleItem().Text.ShouldContain("1,00 TRY");
        second.NextCursor.ShouldBeNull();

        // Ahmet sees none of them, with or without Ayşe's cursor.
        (await TextsAboutAsync(_ahmet.Http, account.Id)).ShouldBeEmpty();
        (await ListAsync(_ahmet.Http, limit: 2, after: first.NextCursor)).Items.ShouldNotContain(notification => notification.Text.Contains(Notification.Mask(account.Id)));
    }

    [Fact]
    public async Task Naming_someone_else_in_the_request_still_returns_only_your_own()
    {
        var (ayseId, ayse) = await api.CreateOtherCustomerAsync();
        var account = await ayse.OpenAccountWithAsync(42m);
        await DeliverAsync();

        // The user comes from the access token. Whatever the request adds, the answer is the caller's own list.
        foreach (var query in new[] { $"?user={ayseId}", $"?userId={ayseId}", $"?limit=100&userId={ayseId}" })
        {
            using var response = await _ahmet.Http.GetAsync(new Uri($"/notifications{query}", UriKind.Relative), Cancellation);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var list = (await response.Content.ReadFromJsonAsync<NotificationListDto>(Cancellation))!;
            list.Items.ShouldNotContain(notification => notification.Text.Contains(Notification.Mask(account.Id)));
        }
    }

    [Fact]
    public async Task A_cursor_that_is_not_one_is_rejected()
    {
        using var response = await _ahmet.Http.GetAsync(new Uri("/notifications?after=not-a-cursor!", UriKind.Relative), Cancellation);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await BankingClient.ErrorCodeAsync(response)).ShouldBe("notifications.invalid_cursor");
    }

    [Fact]
    public async Task Without_a_token_there_is_nothing_to_read()
    {
        using var anonymous = api.CreateAnonymousClient();

        using var response = await anonymous.GetAsync(new Uri("/notifications", UriKind.Relative), Cancellation);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("ledger.cash_deposited.v1", """{"accountId":"01937a2c-0000-7000-8000-000000000001"}""")]
    [InlineData("ledger.account_credited.v1", """{"amount":5,"currency":"TRY"}""")]
    [InlineData("ledger.account_credited.v1", "not json")]
    public async Task An_event_that_cannot_become_a_notification_is_not_retried(string type, string payload)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var inbox = scope.ServiceProvider.GetRequiredService<InboxProcessor<NotificationsDbContext>>();

        // A type it does not handle, an event without an owner, broken JSON: the consumer sends these to the dead
        // letter queue at once (4.3) instead of trying five times.
        await Should.ThrowAsync<UnreadableMessageException>(() => inbox.ProcessAsync(new IncomingMessage(Guid.CreateVersion7(), type, payload), Cancellation));
    }

    /// <summary>Publishes what every module's outbox holds, then hands every waiting message to the Notifications consumer.</summary>
    private async Task DeliverAsync()
    {
        await RelayAsync<LedgerDbContext>();
        await RelayAsync<TransfersDbContext>();
        await RelayAsync<IdentityModuleDbContext>();

        var consumer = api.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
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

    private static async Task<NotificationListDto> ListAsync(HttpClient client, int limit = 100, string? after = null)
    {
        var query = after is null ? $"?limit={limit}" : $"?limit={limit}&after={after}";
        using var response = await client.GetAsync(new Uri($"/notifications{query}", UriKind.Relative), Cancellation);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<NotificationListDto>(Cancellation))!;
    }

    /// <summary>The texts of the caller's notifications about one account, newest first.</summary>
    private static async Task<List<string>> TextsAboutAsync(HttpClient client, Guid accountId) =>
        [.. (await ListAsync(client)).Items.Select(notification => notification.Text).Where(text => text.StartsWith(Notification.Mask(accountId), StringComparison.Ordinal))];

    private static async Task<LoginDto> SignInAsync(HttpClient anonymous, string email)
    {
        using var response = await anonymous.PostAsJsonAsync("/auth/login", new { email, password = BankingApiFactory.Password }, Cancellation);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<LoginDto>(Cancellation))!;
    }
}
