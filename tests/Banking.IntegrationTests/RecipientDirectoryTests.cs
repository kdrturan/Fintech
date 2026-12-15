using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Notifications.Application.Abstractions;
using Banking.Modules.Notifications.Domain;
using Banking.Modules.Notifications.Infrastructure.Delivery;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Modules.Notifications.Infrastructure.Recipients;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// Notifications asking Identity for addresses (6.3), over HTTP with a token of its own, as it will once it runs apart.
/// <see cref="IdentityCalls"/> watches, and where a test needs it, answers in Identity's place: what a healthy Identity
/// never does.
/// </summary>
public sealed class RecipientDirectoryTests(BankingApiFactory api, MailpitFixture mailpit)
    : IClassFixture<BankingApiFactory>, IAsyncLifetime
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await SqlAsync("DELETE FROM notifications.notifications");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Each_address_is_asked_from_identity_and_one_token_serves_them_all()
    {
        var customers = new[] { await RegisterAsync(), await RegisterAsync(), await RegisterAsync() };
        foreach (var customer in customers)
        {
            await StoreAsync(customer.UserId);
        }

        var calls = new IdentityCalls();
        await using var host = Watched(calls);

        (await RunAsync(host)).ShouldBe(3);

        foreach (var customer in customers)
        {
            (await mailpit.SentToAsync(customer.Address)).ShouldHaveSingleItem();
        }

        (calls.Tokens, calls.Contacts).ShouldBe((1, 3));
        var token = calls.ContactTokens.Distinct().ShouldHaveSingleItem();
        new JsonWebToken(token).Audiences.ShouldBe(["banking-internal"]);

        // The next round too: the token is kept until shortly before it expires.
        await StoreAsync(customers[0].UserId);
        (await RunAsync(host)).ShouldBe(1);
        (calls.Tokens, calls.Contacts).ShouldBe((1, 4));
    }

    [Fact]
    public async Task Lookups_waiting_for_a_token_share_the_one_that_is_fetched()
    {
        var customer = await RegisterAsync();
        var calls = new IdentityCalls();
        await using var host = Watched(calls);

        var addresses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => LookUpAsync(host, customer.UserId)));

        addresses.ShouldAllBe(address => address == customer.Address);
        calls.Tokens.ShouldBe(1);
    }

    [Fact]
    public async Task A_token_is_renewed_before_it_expires()
    {
        // Two seconds: renewed halfway, after one.
        var customer = await RegisterAsync();
        var calls = new IdentityCalls();
        await using var host = Watched(calls, builder => builder.UseSetting("Jwt:ServiceTokenLifetime", "00:00:02"));

        await LookUpAsync(host, customer.UserId);
        await LookUpAsync(host, customer.UserId);
        calls.Tokens.ShouldBe(1);

        await Task.Delay(TimeSpan.FromSeconds(1.2), Cancellation);
        await LookUpAsync(host, customer.UserId);
        calls.Tokens.ShouldBe(2);
    }

    [Fact]
    public async Task A_user_identity_does_not_know_counts_an_attempt_like_a_refused_address()
    {
        var stranger = Guid.CreateVersion7();
        var behind = await RegisterAsync();
        await StoreAsync(stranger);
        await StoreAsync(behind.UserId);

        (await RunAsync(api)).ShouldBe(2);

        var refused = await OnlyRowOfAsync(stranger);
        (refused.DeliveryAttempts, refused.DeliveryError, refused.DeliveredAt).ShouldBe((1, "RecipientUnknown 404", null));
        refused.NextDeliveryAt.ShouldNotBeNull();
        (await mailpit.SentToAsync(behind.Address)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task While_identity_cannot_be_reached_nothing_is_counted_and_everything_goes_out_afterwards()
    {
        var customer = await RegisterAsync();
        await StoreAsync(customer.UserId);

        // A port nobody listens on, over a real socket.
        await using (var unreachable = api.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("IdentityClient:BaseUrl", "http://127.0.0.1:1/");
            builder.ConfigureTestServices(services =>
            {
                foreach (var name in new[] { IdentityClientOptions.TokenClientName, IdentityClientOptions.DirectoryClientName })
                {
                    services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler());
                }
            });
        }))
        {
            for (var round = 0; round < 3; round++)
            {
                await Should.ThrowAsync<DeliveryUnavailableException>(() => RunAsync(unreachable));
            }
        }

        var row = await OnlyRowOfAsync(customer.UserId);
        (row.DeliveryAttempts, row.DeliveryError, row.NextDeliveryAt).ShouldBe((0, null, null));

        (await RunAsync(api)).ShouldBe(1);
        (await mailpit.SentToAsync(customer.Address)).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("wrong secret")]
    [InlineData("500")]
    [InlineData("403")]
    [InlineData("not json")]
    [InlineData("no address")]
    [InlineData("too slow")]
    public async Task What_is_wrong_for_every_notification_counts_against_none(string trouble)
    {
        var customer = await RegisterAsync();
        await StoreAsync(customer.UserId);
        var calls = new IdentityCalls
        {
            Answer = trouble switch
            {
                "500" => Respond(HttpStatusCode.InternalServerError),
                "403" => Respond(HttpStatusCode.Forbidden),
                "not json" => Respond(HttpStatusCode.OK, "<html>maintenance</html>"),
                "no address" => Respond(HttpStatusCode.OK, "{}"),
                "too slow" => AnswerTooLateAsync,
                _ => null,
            },
        };
        await using var host = Watched(calls, builder =>
        {
            builder.UseSetting("IdentityClient:Timeout", "00:00:00.3");
            if (trouble == "wrong secret")
            {
                builder.UseSetting("IdentityClient:ClientSecret", "a-wrong-secret-0123456789abcdef0123456789");
            }
        });

        var unavailable = await Should.ThrowAsync<DeliveryUnavailableException>(() => RunAsync(host));

        (await OnlyRowOfAsync(customer.UserId)).DeliveryAttempts.ShouldBe(0);
        if (trouble == "wrong secret")
        {
            // What an operator needs to see in the round's log: this service's credentials are refused.
            unavailable.InnerException.ShouldBeOfType<HttpRequestException>().StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            calls.Contacts.ShouldBe(0);
        }
    }

    [Fact]
    public async Task A_refused_token_is_replaced_once()
    {
        // As after Identity stopped accepting the key the token was signed with: refused once, then a new token works.
        var customer = await RegisterAsync();
        await StoreAsync(customer.UserId);
        var refused = 0;
        var calls = new IdentityCalls
        {
            Answer = _ => Task.FromResult(Interlocked.Increment(ref refused) == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null),
        };
        await using var host = Watched(calls);

        (await RunAsync(host)).ShouldBe(1);

        (calls.Tokens, calls.Contacts).ShouldBe((2, 2));
        calls.ContactTokens.Distinct().Count().ShouldBe(2);
        (await mailpit.SentToAsync(customer.Address)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_token_refused_twice_is_not_tried_a_third_time()
    {
        var customer = await RegisterAsync();
        await StoreAsync(customer.UserId);
        var calls = new IdentityCalls { Answer = Respond(HttpStatusCode.Unauthorized) };
        await using var host = Watched(calls);

        await Should.ThrowAsync<DeliveryUnavailableException>(() => RunAsync(host));

        (calls.Tokens, calls.Contacts).ShouldBe((2, 2));
        (await OnlyRowOfAsync(customer.UserId)).DeliveryAttempts.ShouldBe(0);
    }

    /// <summary>Longer than IdentityClient:Timeout; the client gives up first.</summary>
    private static async Task<HttpResponseMessage?> AnswerTooLateAsync(CancellationToken cancellation)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), cancellation);
        return null;
    }

    private static Func<CancellationToken, Task<HttpResponseMessage?>> Respond(HttpStatusCode status, string? body = null) =>
        _ => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(status)
        {
            Content = body is null ? null : new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        });

    /// <summary>A customer with an address Mailpit takes.</summary>
    private async Task<(Guid UserId, string Address)> RegisterAsync()
    {
        var address = $"customer.{Guid.NewGuid():N}@{MailpitFixture.TakenDomain}";
        var (userId, _) = await api.RegisterAndSignInAsync(address);
        return (userId, address);
    }

    private async Task StoreAsync(Guid userId)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        db.Notifications.Add(Notification.MoneyIn(Guid.CreateVersion7(), userId, Guid.CreateVersion7(), 10m, "TRY"));
        await db.SaveChangesAsync(Cancellation);
    }

    private async Task<Notification> OnlyRowOfAsync(Guid userId)
    {
        await using var scope = api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Notifications.AsNoTracking()
            .SingleAsync(notification => notification.UserId == userId, Cancellation);
    }

    private static async Task<int> RunAsync(WebApplicationFactory<Program> host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NotificationDelivery>().RunOnceAsync(Cancellation);
    }

    private static async Task<string> LookUpAsync(WebApplicationFactory<Program> host, Guid userId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRecipientDirectory>().EmailOfAsync(userId, Cancellation);
    }

    private async Task SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Cancellation);
    }

    /// <summary>The class's API, with every request Notifications sends to Identity going through <paramref name="calls"/>.</summary>
    private WebApplicationFactory<Program> Watched(IdentityCalls calls, Action<IWebHostBuilder>? more = null) =>
        api.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                foreach (var name in new[] { IdentityClientOptions.TokenClientName, IdentityClientOptions.DirectoryClientName })
                {
                    services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(provider => new Watching(BankingApiFactory.InMemoryServer(provider), calls));
                }
            });
            more?.Invoke(builder);
        });

    /// <summary>What Notifications asked Identity, and, for address requests, an answer in Identity's place when there is one.</summary>
    private sealed class IdentityCalls
    {
        private int _tokens;

        private int _contacts;

        public int Tokens => _tokens;

        public int Contacts => _contacts;

        /// <summary>The bearer token on each address request.</summary>
        public ConcurrentQueue<string> ContactTokens { get; } = new();

        /// <summary>Answers an address request instead of Identity; null lets it through.</summary>
        public Func<CancellationToken, Task<HttpResponseMessage?>>? Answer { get; init; }

        public void Token() => Interlocked.Increment(ref _tokens);

        public void Contact(AuthenticationHeaderValue? authorization)
        {
            Interlocked.Increment(ref _contacts);
            ContactTokens.Enqueue(authorization?.Parameter ?? string.Empty);
        }
    }

    private sealed class Watching(HttpMessageHandler server, IdentityCalls calls) : DelegatingHandler(server)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(IdentityInternalApi.TokenPath, StringComparison.Ordinal))
            {
                calls.Token();
                return await base.SendAsync(request, cancellationToken);
            }

            calls.Contact(request.Headers.Authorization);
            return (calls.Answer is null ? null : await calls.Answer(cancellationToken)) ?? await base.SendAsync(request, cancellationToken);
        }
    }
}
