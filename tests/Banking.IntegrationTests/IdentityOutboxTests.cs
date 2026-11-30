using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Banking.Messaging.Outbox;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Identity.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.IntegrationTests;

/// <summary>
/// Identity's security events (4.4): a registration, a sign-in, a refused sign-in and a session revoked for a reused
/// refresh token. Each is written to identity.outbox by the same transaction as the change it reports. Tests of a class
/// run one at a time, and this class has a database of its own.
/// </summary>
public sealed class IdentityOutboxTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private const string Password = BankingApiFactory.Password;

    private readonly HttpClient _anonymous = api.CreateAnonymousClient();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Registering_announces_the_user_without_the_e_mail_address()
    {
        var email = BankingApiFactory.NewEmail();

        var userId = await RegisterAsync(email);

        var message = (await MessagesAboutAsync(userId)).ShouldHaveSingleItem();
        message.Type.ShouldBe("identity.user_registered.v1");
        Payload<UserRegistered>(message).ShouldBe(new UserRegistered(userId));
        message.Payload.ShouldNotContain(email, Case.Insensitive);
        message.Payload.ShouldNotContain("@");
    }

    [Fact]
    public async Task Signing_in_announces_the_session_it_started()
    {
        var email = BankingApiFactory.NewEmail();
        var userId = await RegisterAsync(email);

        await SignInAsync(email);

        var signedIn = Payload<SignedIn>((await MessagesAboutAsync(userId, SignedIn.EventType)).ShouldHaveSingleItem());
        signedIn.ShouldBe(new SignedIn(userId, await SessionOfAsync(userId)));
    }

    [Fact]
    public async Task Refreshing_is_not_signing_in_again()
    {
        var email = BankingApiFactory.NewEmail();
        var userId = await RegisterAsync(email);
        var login = await SignInAsync(email);

        using var refreshed = await RefreshAsync(login.RefreshToken);

        refreshed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await MessagesAboutAsync(userId, SignedIn.EventType)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_wrong_password_announces_the_refused_sign_in()
    {
        var email = BankingApiFactory.NewEmail();
        var userId = await RegisterAsync(email);

        using var response = await LoginAsync(email, "Wrong-Horse-9");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        Payload<SignInFailed>((await MessagesAboutAsync(userId, SignInFailed.EventType)).ShouldHaveSingleItem())
            .ShouldBe(new SignInFailed(userId, "auth.invalid_credentials"));
    }

    [Fact]
    public async Task The_attempt_that_locks_the_user_out_and_every_one_after_it_are_announced_as_locked_out()
    {
        var email = BankingApiFactory.NewEmail();
        var userId = await RegisterAsync(email);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var wrong = await LoginAsync(email, "Wrong-Horse-9");
        }

        // While locked out even the right password is refused, and that is announced too.
        using var right = await LoginAsync(email, Password);

        var reasons = (await MessagesAboutAsync(userId, SignInFailed.EventType)).Select(message => Payload<SignInFailed>(message).Reason);
        reasons.ShouldBe(["auth.invalid_credentials", "auth.invalid_credentials", "auth.invalid_credentials", "auth.invalid_credentials", "auth.locked_out", "auth.locked_out"]);
        (await MessagesAboutAsync(userId, SignedIn.EventType)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_sign_in_with_an_unknown_address_announces_nothing()
    {
        var before = await CountMessagesAsync();

        using var response = await LoginAsync(BankingApiFactory.NewEmail(), Password);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await CountMessagesAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task Reusing_a_refresh_token_announces_the_revoked_session_once()
    {
        var email = BankingApiFactory.NewEmail();
        var userId = await RegisterAsync(email);
        var first = await SignInAsync(email);
        using var second = await RefreshAsync(first.RefreshToken);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);

        // The reuse revokes the session. The thief and the customer keep trying; the session is already revoked.
        using var reuse = await RefreshAsync(first.RefreshToken);
        using var again = await RefreshAsync(first.RefreshToken);

        reuse.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        again.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        Payload<SessionRevokedForReuse>((await MessagesAboutAsync(userId, SessionRevokedForReuse.EventType)).ShouldHaveSingleItem())
            .ShouldBe(new SessionRevokedForReuse(userId, await SessionOfAsync(userId)));
    }

    [Fact]
    public async Task If_the_message_cannot_be_stored_the_user_is_not_registered()
    {
        var email = BankingApiFactory.NewEmail();

        await RefuseOutboxRowsAsync(async () =>
        {
            using var response = await _anonymous.PostAsJsonAsync("/auth/register", new { email, password = Password }, Cancellation);
            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        });

        await using var scope = api.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<UserManager<User>>().FindByEmailAsync(email)).ShouldBeNull();
    }

    [Fact]
    public async Task If_the_message_cannot_be_stored_the_wrong_password_is_not_counted()
    {
        var email = BankingApiFactory.NewEmail();
        var userId = await RegisterAsync(email);

        await RefuseOutboxRowsAsync(async () =>
        {
            using var response = await LoginAsync(email, "Wrong-Horse-9");
            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        });

        // Counted apart, five such attempts would lock the user out with nothing in the audit to say why.
        await using var scope = api.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        (await users.GetAccessFailedCountAsync((await users.FindByIdAsync(userId.ToString()))!)).ShouldBe(0);
    }

    [Fact]
    public async Task The_relay_publishes_identity_s_messages()
    {
        await using var probe = await BrokerProbe.ListenAsync(api.RabbitMqConnectionString, api.Exchange);
        var userId = await RegisterAsync(BankingApiFactory.NewEmail());
        var waiting = (await MessagesAboutAsync(userId)).ShouldHaveSingleItem();

        await using (var scope = api.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OutboxRelay<IdentityModuleDbContext>>().RunOnceAsync(Cancellation);
        }

        var received = (await probe.DrainAsync()).Where(message => message.BasicProperties.MessageId == waiting.Id.ToString()).ShouldHaveSingleItem();
        received.RoutingKey.ShouldBe("identity.user_registered.v1");
        (await MessagesAboutAsync(userId)).ShouldHaveSingleItem().PublishedAt.ShouldNotBeNull();
    }

    private const string RefuseOutboxRows = """
        CREATE FUNCTION identity.refuse_outbox_row() RETURNS trigger LANGUAGE plpgsql AS
        $$ BEGIN RAISE EXCEPTION 'The outbox refuses this row (test).'; END $$;
        CREATE TRIGGER refuse_outbox_row BEFORE INSERT ON identity.outbox
        FOR EACH ROW EXECUTE FUNCTION identity.refuse_outbox_row();
        """;

    private const string AcceptOutboxRows = """
        DROP TRIGGER refuse_outbox_row ON identity.outbox;
        DROP FUNCTION identity.refuse_outbox_row();
        """;

    private async Task RefuseOutboxRowsAsync(Func<Task> meanwhile)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();

        await db.Database.ExecuteSqlRawAsync(RefuseOutboxRows, Cancellation);
        try
        {
            await meanwhile();
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(AcceptOutboxRows, CancellationToken.None);
        }
    }

    private async Task<Guid> RegisterAsync(string email)
    {
        using var response = await _anonymous.PostAsJsonAsync("/auth/register", new { email, password = Password }, Cancellation);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<RegisteredUserDto>(Cancellation))!.Id;
    }

    private Task<HttpResponseMessage> LoginAsync(string email, string password) =>
        _anonymous.PostAsJsonAsync("/auth/login", new { email, password }, Cancellation);

    private async Task<LoginDto> SignInAsync(string email)
    {
        using var response = await LoginAsync(email, Password);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<LoginDto>(Cancellation))!;
    }

    private Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        _anonymous.PostAsJsonAsync("/auth/refresh", new { refreshToken }, Cancellation);

    /// <summary>The user's only session.</summary>
    private async Task<Guid> SessionOfAsync(Guid userId)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        return (await db.Sessions.AsNoTracking().SingleAsync(session => session.UserId == userId, Cancellation)).Id.Value;
    }

    private static T Payload<T>(OutboxMessage message)
        where T : class =>
        JsonSerializer.Deserialize<T>(message.Payload, JsonSerializerOptions.Web).ShouldNotBeNull();

    /// <summary>Oldest first: ids are UUIDv7, and these messages were written by separate requests.</summary>
    private async Task<List<OutboxMessage>> MessagesAboutAsync(Guid userId, string? type = null)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>();
        var all = await db.Outbox.AsNoTracking().OrderBy(message => message.Id).ToListAsync(Cancellation);

        return
        [
            .. all.Where(message =>
                JsonDocument.Parse(message.Payload).RootElement.GetProperty("userId").GetGuid() == userId
                && (type is null || message.Type == type)),
        ];
    }

    private async Task<int> CountMessagesAsync()
    {
        await using var scope = api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IdentityModuleDbContext>().Outbox.CountAsync(Cancellation);
    }
}
