using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Banking.Messaging;
using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Audit.Domain;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Web.Cleanup;
using Banking.Web.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// What is new because Notifications runs apart (6.4): it checks tokens with keys it reads from the bank, has a database
/// neither side can reach across, and shares the broker and the rate limit with a process it knows nothing about.
/// What it does with events is <see cref="NotificationsTests"/>.
/// </summary>
public sealed class NotificationsServiceTests(NotificationsServiceFactory service) : IClassFixture<NotificationsServiceFactory>
{
    private readonly BankingApiFactory _bank = service.Bank;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public void Outside_development_neither_process_starts_with_a_password_from_the_repository()
    {
        using var bank = _bank.WithWebHostBuilder(builder => builder
            .UseEnvironment(Environments.Production)
            .UseSetting("ConnectionStrings:Banking", "Host=nowhere.invalid;Username=banking_app;Password=banking_app"));
        Should.Throw<InvalidOperationException>(() => bank.CreateClient()).Message.ShouldContain("ConnectionStrings:Banking");

        using var notifications = service.WithWebHostBuilder(builder => builder
            .UseEnvironment(Environments.Production)
            .UseSetting("ConnectionStrings:Notifications", "Host=nowhere.invalid;Username=notifications_app;Password=notifications_app"));
        Should.Throw<InvalidOperationException>(() => notifications.CreateClient()).Message.ShouldContain("ConnectionStrings:Notifications");
    }

    [Fact]
    public async Task Each_process_answers_for_its_own_endpoints_only()
    {
        var ahmet = _bank.CreateBankingClient();
        using var atTheService = service.CreateClientOf(ahmet);

        (await StatusAsync(atTheService, "/notifications")).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(ahmet.Http, "/notifications")).ShouldBe(HttpStatusCode.NotFound);
        (await StatusAsync(atTheService, "/accounts")).ShouldBe(HttpStatusCode.NotFound);
        (await StatusAsync(atTheService, "/.well-known/jwks.json")).ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_service_token_is_no_users_token_here_either()
    {
        using var anonymous = _bank.CreateAnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/{IdentityInternalApi.TokenPath}")
        {
            Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")]),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            $"{BankingApiFactory.ServiceClientId}:{Uri.EscapeDataString(BankingApiFactory.ServiceSecret)}")));
        using var issued = await anonymous.SendAsync(request, Cancellation);
        issued.StatusCode.ShouldBe(HttpStatusCode.OK);
        var token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("access_token").GetString();

        using var client = service.CreateClientWith(new AuthenticationHeaderValue("Bearer", token));

        (await StatusAsync(client, "/notifications")).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Until_it_has_read_the_keys_it_is_alive_but_not_ready_and_afterwards_it_needs_the_bank_no_more()
    {
        var reachable = false;
        await using var host = service.WithWebHostBuilder(builder => NotificationsServiceFactory.SendToIdentityThrough(
            builder,
            () => new Switched(_bank.Server.CreateHandler(), () => reachable)));
        using var probe = host.CreateClient();
        using var ahmet = host.CreateClient();
        ahmet.DefaultRequestHeaders.Authorization = _bank.CreateBankingClient().Http.DefaultRequestHeaders.Authorization;

        // It would answer every customer with 401, which tells their client to sign them out.
        (await StatusAsync(probe, "/health/ready")).ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await StatusAsync(probe, "/health/live")).ShouldBe(HttpStatusCode.OK);

        reachable = true;
        (await StatusAsync(probe, "/health/ready")).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(ahmet, "/notifications")).ShouldBe(HttpStatusCode.OK);

        reachable = false;
        (await StatusAsync(probe, "/health/ready")).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(ahmet, "/notifications")).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Neither_process_can_connect_to_the_others_database()
    {
        // With the credentials each has, towards the database it has no business in, on the same server.
        var bank = new NpgsqlConnectionStringBuilder(_bank.ConnectionString);
        var own = new NpgsqlConnectionStringBuilder(service.ConnectionString);
        (bank.Host, bank.Port).ShouldBe((own.Host, own.Port));
        (bank.Database, own.Database) = (own.Database, bank.Database);

        foreach (var crossed in new[] { bank, own })
        {
            await using var connection = new NpgsqlConnection(crossed.ConnectionString);
            var refused = await Should.ThrowAsync<PostgresException>(() => connection.OpenAsync(Cancellation));
            refused.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
        }
    }

    [Theory]
    [InlineData("DROP TABLE notifications.notifications")]
    [InlineData("ALTER TABLE notifications.inbox ADD COLUMN note text")]
    [InlineData("TRUNCATE notifications.inbox")]
    [InlineData("CREATE SCHEMA anything")]
    public async Task The_service_cannot_change_what_its_tables_are(string sql)
    {
        var refused = await Should.ThrowAsync<PostgresException>(() => service.SqlAsync(sql));
        refused.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Both_consumers_get_their_own_copy_of_an_event_in_their_own_process()
    {
        var audit = _bank.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>();
        var notifications = service.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
        await audit.DeclareAsync(Cancellation);
        await notifications.DeclareAsync(Cancellation);
        var ahmet = _bank.CreateBankingClient();
        var account = await ahmet.OpenAccountWithAsync(40m);
        await using (var scope = _bank.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OutboxRelay<LedgerDbContext>>().RunOnceAsync(Cancellation);
        }

        // One publish, two queues: neither consumer takes the message away from the other.
        await ConsumeAllAsync(audit);
        await ConsumeAllAsync(notifications);

        using var client = service.CreateClientOf(ahmet);
        var list = await client.GetFromJsonAsync<NotificationListDto>("/notifications", Cancellation);
        list!.Items.ShouldContain(notification => notification.Text.EndsWith("40,00 TRY geldi.", StringComparison.Ordinal));
        await using var records = _bank.Services.CreateAsyncScope();
        (await records.ServiceProvider.GetRequiredService<AuditDbContext>().Records
            .CountAsync(record => record.Subject == AuditSubject.Account(account.Id) && record.EventType == AccountCredited.EventType, Cancellation)).ShouldBe(1);
    }

    [Fact]
    public async Task A_message_that_fails_on_every_delivery_is_counted_once_when_the_queue_sets_it_aside()
    {
        await using var host = service.WithWebHostBuilder(builder => builder.UseSetting("MessageConsumers:RetryDelay", "00:00:00.001"));
        var notifications = host.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
        await notifications.DeclareAsync(Cancellation);
        using var dead = Meters.Collect<long>(host.Services, MessagingMetrics.MeterName, MessagingMetrics.DeadLettered);

        // A credit the handler reads without trouble, but cannot store: its table is gone.
        var credit = new AccountCredited(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), _bank.CustomerId, 10m, "TRY");
        await BrokerProbe.PublishAsync(
            _bank.RabbitMqConnectionString,
            _bank.Exchange,
            AccountCredited.EventType,
            JsonSerializer.Serialize(credit, JsonSerializerOptions.Web),
            Guid.CreateVersion7().ToString());

        await service.AsOwnerAsync("ALTER TABLE notifications.notifications RENAME TO notifications_gone");
        try
        {
            await ConsumeAllAsync(notifications);
        }
        finally
        {
            await service.AsOwnerAsync("ALTER TABLE notifications.notifications_gone RENAME TO notifications");
        }

        // Five deliveries, five failures, one message set aside.
        var measurement = dead.GetMeasurementSnapshot().ShouldHaveSingleItem();
        measurement.Tags[MessagingMetrics.ConsumerTag].ShouldBe("notifications");
        measurement.Tags[MessagingMetrics.ReasonTag].ShouldBe(MessagingMetrics.DeliveryLimit);
    }

    [Fact]
    public async Task It_removes_its_own_expired_inbox_rows()
    {
        var (old, recent) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await service.SqlAsync(
            "INSERT INTO notifications.inbox (message_id, consumer, type, handled_at) VALUES "
            + $"('{old}', 'notifications', 'tests.happened.v1', now() - interval '31 days'), "
            + $"('{recent}', 'notifications', 'tests.happened.v1', now() - interval '29 days')");

        var removed = await service.Services.GetRequiredService<CleanupRunner>().RunOnceAsync(Cancellation);

        // Its own table and no other: the bank's cleanup jobs stayed with the bank.
        removed.ShouldHaveSingleItem().ShouldBe(new KeyValuePair<string, int>("notifications.inbox", 1));
    }

    [Fact]
    public async Task A_customers_general_limit_is_one_limit_for_both_processes()
    {
        var prefix = $"test.{Guid.NewGuid():N}";
        await using var bank = _bank.WithWebHostBuilder(builder => builder
            .UseSetting("RateLimits:Enabled", "true")
            .UseSetting("RateLimits:KeyPrefix", prefix)
            .UseSetting("RateLimits:Policies:general:PermitLimit", "2"));
        await using var host = service.WithWebHostBuilder(builder => builder
            .UseSetting("RateLimits:Enabled", "true")
            .UseSetting("RateLimits:KeyPrefix", prefix)
            .UseSetting("RateLimits:Policies:general:PermitLimit", "2"));
        var signedIn = _bank.CreateBankingClient().Http.DefaultRequestHeaders.Authorization;
        using var atTheBank = bank.CreateClient();
        using var atTheService = host.CreateClient();
        atTheBank.DefaultRequestHeaders.Authorization = signedIn;
        atTheService.DefaultRequestHeaders.Authorization = signedIn;

        (await StatusAsync(atTheBank, "/accounts")).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(atTheService, "/notifications")).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(atTheService, "/notifications")).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Its_logs_traces_and_metrics_leave_under_its_own_name()
    {
        await using var receiver = await OtlpReceiver.StartAsync();
        await using var host = service.WithWebHostBuilder(builder => builder
            .UseSetting(BankingLogging.OtlpEndpointKey, receiver.Endpoint)
            .UseSetting("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf")
            .UseSetting("OTEL_BSP_SCHEDULE_DELAY", "100")
            .UseSetting("OTEL_METRIC_EXPORT_INTERVAL", "100"));
        using var client = host.CreateClient();
        (await StatusAsync(client, "/notifications")).ShouldBe(HttpStatusCode.Unauthorized);

        foreach (var path in new[] { "/v1/logs", "/v1/traces", "/v1/metrics" })
        {
            string? body = null;
            for (var attempt = 0; attempt < 100 && body is null; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
                body = receiver.Received.Where(item => item.Path == path).Select(item => item.Body).FirstOrDefault();
            }

            body.ShouldNotBeNull(path).ShouldContain("banking-notifications");
        }
    }

    [Theory]
    [InlineData("Jwt:JwksUrl", "", "Jwt:JwksUrl")]
    [InlineData("Jwt:AllowHttpJwks", "false", "Jwt:JwksUrl")]
    [InlineData("IdentityClient:BaseUrl", "ftp://identity/", "IdentityClient:BaseUrl")]
    [InlineData("IdentityClient:AllowHttp", "false", "IdentityClient:BaseUrl")]
    [InlineData("IdentityClient:ClientSecret", "short", "IdentityClient:ClientSecret")]
    [InlineData("IdentityClient:ClientId", "", "IdentityClient:ClientId")]
    [InlineData("IdentityClient:Timeout", "00:01:00", "IdentityClient:Timeout")]
    public void Wrong_settings_stop_the_service_from_starting(string key, string value, string expected)
    {
        using var misconfigured = service.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        Should.Throw<Exception>(() => misconfigured.Services).Message.ShouldContain(expected);
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Cancellation);
        return response.StatusCode;
    }

    private static async Task ConsumeAllAsync<TContext>(RabbitMqConsumer<TContext> consumer)
        where TContext : DbContext
    {
        while (await consumer.ConsumeOnceAsync(Cancellation))
        {
        }
    }

    /// <summary>The way to the bank, which a test can close: refused as a connection to a process that is down.</summary>
    private sealed class Switched(HttpMessageHandler bank, Func<bool> reachable) : DelegatingHandler(bank)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reachable() ? base.SendAsync(request, cancellationToken) : throw new HttpRequestException("Connection refused.");
    }
}
