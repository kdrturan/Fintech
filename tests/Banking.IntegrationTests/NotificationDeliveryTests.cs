using Banking.Messaging.Inbox;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Notifications.Application.Abstractions;
using Banking.Modules.Notifications.Domain;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Notifications.Infrastructure.Delivery;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Ops;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// Sending notifications after they are stored (6.2), to a real mail server (Mailpit). The background loop is off;
/// <see cref="RunAsync"/> runs one round of it. What a healthy server never does comes from <see cref="ScriptedSmtpServer"/>.
/// Except in the first test, addresses come from a stand-in directory (<see cref="_delivery"/>), so notifications can be
/// stored for users nobody registered; asking Identity for them is <see cref="RecipientDirectoryTests"/>.
/// </summary>
public sealed class NotificationDeliveryTests(BankingApiFactory api, MailpitFixture mailpit, PostgresFixture postgres)
    : IClassFixture<BankingApiFactory>, IAsyncLifetime
{
    private const string GoneAddress = "ayse.yilmaz@gone.example";

    /// <summary>The class's API with addresses made of the user's id: <c>{id}@customers.banking.invalid</c>, which Mailpit takes.</summary>
    private readonly WebApplicationFactory<Program> _delivery = api.WithWebHostBuilder(builder =>
        builder.ConfigureTestServices(services => services.AddSingleton<IRecipientDirectory>(new Recipients(Guid.Empty))));

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>Each test starts with nothing waiting: a round takes whatever waits, also what another test left.</summary>
    public async ValueTask InitializeAsync() => await SqlAsync("DELETE FROM notifications.notifications");

    public async ValueTask DisposeAsync() => await _delivery.DisposeAsync();

    [Fact]
    public async Task An_event_is_stored_first_and_sent_by_the_next_round_once_to_the_address_identity_has()
    {
        // A real customer: the class's API asks itself for the address, over HTTP, as Notifications will from afar.
        var address = $"ayse.{Guid.NewGuid():N}@{MailpitFixture.TakenDomain}";
        var (user, _) = await api.RegisterAndSignInAsync(address);
        var account = Guid.CreateVersion7();
        var payload = $$"""{"accountId":"{{account}}","ownerId":"{{user}}","amount":250,"currency":"TRY"}""";
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var inbox = scope.ServiceProvider.GetRequiredService<InboxProcessor<NotificationsDbContext>>();
            await inbox.ProcessAsync(new IncomingMessage(Guid.CreateVersion7(), AccountCredited.EventType, payload), Cancellation);
        }

        // Handled and committed, and nothing has been sent: the handler only stores.
        var stored = await OnlyRowOfAsync(user);
        stored.DeliveredAt.ShouldBeNull();
        (await mailpit.SentToAsync(address)).ShouldBeEmpty();

        (await RunAsync(api)).ShouldBe(1);

        var mail = (await mailpit.SentToAsync(address)).ShouldHaveSingleItem();
        mail.From.Address.ShouldBe("no-reply@banking.example");
        mail.To.ShouldHaveSingleItem().Address.ShouldBe(address);
        mail.Subject.ShouldBe("Hesabınıza para geldi");
        mail.Text.Trim().ShouldBe($"{Notification.Mask(account)} ile biten hesabınıza 250,00 TRY geldi.");
        mail.MessageID.ShouldBe($"{stored.Id:N}@banking.example");
        var sent = await OnlyRowOfAsync(user);
        sent.DeliveredAt.ShouldNotBeNull();
        sent.DeliveryAttempts.ShouldBe(0);

        (await RunAsync(api)).ShouldBe(0);
        (await mailpit.SentToAsync(address)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_refused_recipient_counts_an_attempt_and_waits_while_the_ones_behind_it_go_out()
    {
        var logs = new CapturedLogs();
        var (gone, fine) = (await StoreAsync(), await StoreAsync());
        await using var host = WithRecipients(gone.UserId, logs.Install);

        var before = DateTimeOffset.UtcNow;
        (await RunAsync(host)).ShouldBe(2);

        var refused = await OnlyRowOfAsync(gone.UserId);
        refused.DeliveredAt.ShouldBeNull();
        refused.DeliveryAttempts.ShouldBe(1);
        refused.DeliveryError.ShouldBe("RecipientNotAccepted 550");
        refused.NextDeliveryAt.ShouldNotBeNull().ShouldBeInRange(before + TimeSpan.FromSeconds(59), DateTimeOffset.UtcNow + TimeSpan.FromSeconds(61));
        refused.DeliverySetAsideAt.ShouldBeNull();

        // Over the same connection, right after the refusal.
        (await mailpit.SentToAsync(fine.UserId)).ShouldHaveSingleItem();

        // Not due yet: the next round leaves it alone.
        (await RunAsync(host)).ShouldBe(0);
        (await OnlyRowOfAsync(gone.UserId)).DeliveryAttempts.ShouldBe(1);

        // Neither the address nor the text reaches a log.
        var lines = logs.Events.Select(logEvent => CapturedLogs.Everything(logEvent) + logEvent.Exception).ToList();
        lines.ShouldContain(line => line.Contains(gone.Id.ToString(), StringComparison.Ordinal) && line.Contains("RecipientNotAccepted 550", StringComparison.Ordinal));
        lines.ShouldNotContain(line => line.Contains("gone.example", StringComparison.Ordinal) || line.Contains("ile biten", StringComparison.Ordinal));
    }

    [Fact]
    public async Task After_five_failures_it_is_set_aside_until_an_operator_gives_it_back()
    {
        var gone = await StoreAsync();
        await using (var host = WithRecipients(gone.UserId))
        {
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                (await OnlyRowOfAsync(gone.UserId)).DeliverySetAsideAt.ShouldBeNull();
                (await RunAsync(host)).ShouldBe(1);
                (await OnlyRowOfAsync(gone.UserId)).DeliveryAttempts.ShouldBe(attempt);
                await SqlAsync("UPDATE notifications.notifications SET next_delivery_at = now() WHERE next_delivery_at IS NOT NULL");
            }

            (await OnlyRowOfAsync(gone.UserId)).DeliverySetAsideAt.ShouldNotBeNull();
            (await RunAsync(host)).ShouldBe(0);
        }

        // The address works again, but nobody has said so: it stays aside.
        (await RunAsync(_delivery)).ShouldBe(0);

        using var output = new StringWriter();
        Func<string, string?> settings = name => name == "ConnectionStrings__Banking" ? api.ConnectionString : null;
        (await OpsCommands.RunAsync(["notifications", "release", "--notification", Guid.NewGuid().ToString()], settings, output, Cancellation)).ShouldBe(0);
        (await OpsCommands.RunAsync(["notifications", "release", "--notification", gone.Id.ToString()], settings, output, Cancellation)).ShouldBe(0);
        output.ToString().ShouldContain("0 notification(s) given back");
        output.ToString().ShouldContain("1 notification(s) given back");

        (await RunAsync(_delivery)).ShouldBe(1);
        (await mailpit.SentToAsync(gone.UserId)).ShouldHaveSingleItem();

        // A delivered one is never given back: that would send it again.
        (await OpsCommands.RunAsync(["notifications", "release"], settings, output, Cancellation)).ShouldBe(0);
        (await RunAsync(_delivery)).ShouldBe(0);
    }

    [Fact]
    public async Task While_the_mail_server_is_down_nothing_is_counted_and_everything_goes_out_afterwards()
    {
        var waiting = new[] { await StoreAsync(), await StoreAsync() };
        await using (var offline = _delivery.WithWebHostBuilder(builder => builder.UseSetting("Smtp:Host", "127.0.0.1").UseSetting("Smtp:Port", "1")))
        {
            for (var round = 0; round < 6; round++)
            {
                await Should.ThrowAsync<DeliveryUnavailableException>(() => RunAsync(offline));
            }
        }

        foreach (var notification in waiting)
        {
            var row = await OnlyRowOfAsync(notification.UserId);
            (row.DeliveryAttempts, row.DeliveryError, row.NextDeliveryAt).ShouldBe((0, null, null));
        }

        (await RunAsync(_delivery)).ShouldBe(2);
        foreach (var notification in waiting)
        {
            (await mailpit.SentToAsync(notification.UserId)).ShouldHaveSingleItem();
        }
    }

    [Theory]
    [InlineData("", ScriptedSmtpServer.Silence)]
    [InlineData("", "554 not today")]
    [InlineData("MAIL FROM", "550 sender not known here")]
    [InlineData("MAIL FROM", "421 closing down")]
    [InlineData("RCPT TO", "421 closing down")]
    public async Task What_is_wrong_for_every_notification_counts_against_none(string command, string answer)
    {
        var notification = await StoreAsync();
        await using var server = Misbehaving(command, answer);
        await using var host = WithServer(server);

        await Should.ThrowAsync<DeliveryUnavailableException>(() => RunAsync(host));

        (await OnlyRowOfAsync(notification.UserId)).DeliveryAttempts.ShouldBe(0);
    }

    [Theory]
    [InlineData("RCPT TO", "450 busy, come back later", "RecipientNotAccepted 450")]
    [InlineData(".", "554 looks like spam", "MessageNotAccepted 554")]
    [InlineData(".", ScriptedSmtpServer.Silence, "TimeoutException")]
    [InlineData("RCPT TO", ScriptedSmtpServer.HangUp, "SmtpProtocolException")]
    public async Task What_goes_wrong_with_one_notification_is_counted_and_the_next_one_gets_its_turn(string command, string answer, string error)
    {
        var (first, second) = (await StoreAsync(), await StoreAsync());
        await using var server = Misbehaving(command, answer, times: 1);
        await using var host = WithServer(server);

        (await RunAsync(host)).ShouldBe(2);

        var failed = await OnlyRowOfAsync(first.UserId);
        (failed.DeliveryAttempts, failed.DeliveryError, failed.DeliveredAt).ShouldBe((1, error, null));
        (await OnlyRowOfAsync(second.UserId)).DeliveredAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_server_that_offers_no_encryption_gets_nothing_when_encryption_is_asked_for()
    {
        var notification = await StoreAsync();
        await using var server = new ScriptedSmtpServer(ScriptedSmtpServer.Healthy).Start();
        await using var host = WithServer(server, builder => builder.UseSetting("Smtp:Security", "StartTls"));

        await Should.ThrowAsync<DeliveryUnavailableException>(() => RunAsync(host));

        server.Commands.ShouldNotContain(command => command.StartsWith("MAIL", StringComparison.Ordinal) || command.StartsWith("RCPT", StringComparison.Ordinal));
        (await OnlyRowOfAsync(notification.UserId)).DeliveredAt.ShouldBeNull();
    }

    [Fact]
    public async Task A_crash_after_sending_sends_again_with_the_same_message_id()
    {
        var (first, second) = (await StoreAsync(), await StoreAsync());
        using var crash = new CancellationTokenSource();
        await using (var host = WithSender(inner => new AfterSending(inner, second.Id, () =>
        {
            crash.Cancel();
            throw new OperationCanceledException(crash.Token);
        })))
        {
            await Should.ThrowAsync<OperationCanceledException>(() => RunAsync(host, crash.Token));
        }

        (await OnlyRowOfAsync(second.UserId)).DeliveredAt.ShouldBeNull();
        (await RunAsync(_delivery)).ShouldBe(1);

        // At least once: the second was sent twice, recognisably the same. The first, already marked, was not repeated.
        var mails = await mailpit.SentToAsync(second.UserId);
        mails.Select(mail => mail.MessageID).ShouldBe([$"{second.Id:N}@banking.example", $"{second.Id:N}@banking.example"]);
        (await mailpit.SentToAsync(first.UserId)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_shutdown_right_after_sending_still_marks_what_was_sent()
    {
        var (sent, behind) = (await StoreAsync(), await StoreAsync());
        using var shutdown = new CancellationTokenSource();
        await using var host = WithSender(inner => new AfterSending(inner, sent.Id, shutdown.Cancel));

        await Should.ThrowAsync<OperationCanceledException>(() => RunAsync(host, shutdown.Token));

        (await OnlyRowOfAsync(sent.UserId)).DeliveredAt.ShouldNotBeNull();
        (await OnlyRowOfAsync(behind.UserId)).DeliveryAttempts.ShouldBe(0);
    }

    [Fact]
    public async Task Several_instances_at_once_send_each_notification_once()
    {
        var notifications = new List<Notification>();
        for (var i = 0; i < 30; i++)
        {
            notifications.Add(await StoreAsync());
        }

        var taken = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunAsync(_delivery)));

        taken.Sum().ShouldBe(30);
        foreach (var notification in notifications)
        {
            (await mailpit.SentToAsync(notification.UserId)).ShouldHaveSingleItem();
        }
    }

    [Fact]
    public async Task The_background_loop_sends_by_itself_and_measures_what_waits_and_what_is_set_aside()
    {
        var (gone, fine) = (await StoreAsync(), await StoreAsync());
        await SqlAsync($"UPDATE notifications.notifications SET created_at = now() - interval '1 hour' WHERE id = '{gone.Id}'");
        await using var host = WithRecipients(gone.UserId, builder => builder
            .UseSetting("NotificationDelivery:Interval", "00:00:00.1")
            .UseSetting("NotificationDelivery:MaxAttempts", "2")
            .UseSetting("NotificationDelivery:Enabled", "true"));
        using var age = Meters.Collect<double>(host.Services, NotificationMetrics.MeterName, NotificationMetrics.OldestWaitingAge);
        using var setAside = Meters.Collect<int>(host.Services, NotificationMetrics.MeterName, NotificationMetrics.SetAside);

        // One failed attempt so far: it still waits, since an hour, and is not set aside.
        (await Meters.ObserveAsync(age, seconds => seconds > 0)).ShouldBeInRange(3600, 3700);
        (await Meters.ObserveAsync(setAside, count => count == 0)).ShouldBe(0);
        await SqlAsync("UPDATE notifications.notifications SET next_delivery_at = now() WHERE next_delivery_at IS NOT NULL");
        await Meters.ObserveAsync(setAside, count => count == 1);

        // Set aside is not waiting: it has its own number, and would hide everything younger in this one.
        await Meters.ObserveAsync(age, seconds => seconds == 0);
        (await mailpit.SentToAsync(fine.UserId)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Every_attempt_is_counted_a_failed_one_with_its_reason()
    {
        var (gone, _) = (await StoreAsync(), await StoreAsync());
        await using var host = WithRecipients(gone.UserId);
        using var delivered = Meters.Collect<long>(host.Services, NotificationMetrics.MeterName, NotificationMetrics.DeliveredCount);
        using var failed = Meters.Collect<long>(host.Services, NotificationMetrics.MeterName, NotificationMetrics.FailedCount);

        await RunAsync(host);

        delivered.GetMeasurementSnapshot().ShouldHaveSingleItem().Value.ShouldBe(1);
        var failure = failed.GetMeasurementSnapshot().ShouldHaveSingleItem();
        failure.Value.ShouldBe(1);
        failure.Tags.ShouldHaveSingleItem().ShouldBe(new KeyValuePair<string, object?>(NotificationMetrics.ReasonTag, "RecipientNotAccepted 550"));
    }

    [Theory]
    [InlineData("NotificationDelivery:Interval", "00:00:00")]
    [InlineData("NotificationDelivery:BatchSize", "0")]
    [InlineData("NotificationDelivery:MaxAttempts", "0")]
    [InlineData("NotificationDelivery:RetryDelay", "00:00:00")]
    [InlineData("Smtp:Host", "")]
    [InlineData("Smtp:Port", "0")]
    [InlineData("Smtp:From", "no address")]
    [InlineData("Smtp:Timeout", "00:05:00")]
    [InlineData("Smtp:UserName", "bank")]
    public void Wrong_delivery_settings_stop_the_application_from_starting(string key, string value)
    {
        using var misconfigured = api.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        Should.Throw<Exception>(() => misconfigured.Services).Message.ShouldContain(key);
    }

    [Fact]
    public async Task Notifications_from_before_the_delivery_are_not_sent_when_it_arrives()
    {
        // A database as it was before 6.2, with a notification in it.
        var database = await postgres.CreateDatabaseAsync();
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(database.Owner, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", NotificationsDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options;
        await using var db = new NotificationsDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("InitialNotifications", Cancellation);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO notifications.notifications (id, user_id, kind, text, message_id) VALUES ({Guid.NewGuid()}, {Guid.NewGuid()}, 'MoneyIn', 'old', {Guid.NewGuid()})",
            Cancellation);

        await migrator.MigrateAsync(cancellationToken: Cancellation);

        (await db.Notifications.AsNoTracking().SingleAsync(Cancellation)).DeliveredAt.ShouldNotBeNull();
    }

    private async Task<Notification> StoreAsync()
    {
        var notification = Notification.MoneyIn(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 10m, "TRY");
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        db.Notifications.Add(notification);
        await db.SaveChangesAsync(Cancellation);
        return notification;
    }

    private async Task<Notification> OnlyRowOfAsync(Guid userId)
    {
        await using var scope = api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Notifications.AsNoTracking()
            .SingleAsync(notification => notification.UserId == userId, Cancellation);
    }

    private static async Task<int> RunAsync(WebApplicationFactory<Program> host, CancellationToken? cancellation = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NotificationDelivery>().RunOnceAsync(cancellation ?? Cancellation);
    }

    private async Task SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Cancellation);
    }

    private static ScriptedSmtpServer Misbehaving(string command, string answer, int times = int.MaxValue)
    {
        var left = times;
        return new ScriptedSmtpServer(received =>
        {
            var concerned = command.Length == 0 ? received.Length == 0 : received.StartsWith(command, StringComparison.Ordinal);
            return concerned && left-- > 0 ? answer : ScriptedSmtpServer.Healthy(received);
        }).Start();
    }

    private WebApplicationFactory<Program> WithServer(ScriptedSmtpServer server, Action<IWebHostBuilder>? more = null) =>
        _delivery.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Smtp:Host", "127.0.0.1");
            builder.UseSetting("Smtp:Port", server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Smtp:Timeout", "00:00:01");
            more?.Invoke(builder);
        });

    /// <summary>One user's address is one Mailpit refuses; everyone else's is taken.</summary>
    private WebApplicationFactory<Program> WithRecipients(Guid goneUser, Action<IWebHostBuilder>? more = null) =>
        _delivery.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services => services.AddSingleton<IRecipientDirectory>(new Recipients(goneUser)));
            more?.Invoke(builder);
        });

    private WebApplicationFactory<Program> WithSender(Func<INotificationSender, INotificationSender> wrap) =>
        _delivery.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var registered = services.Last(service => service.ServiceType == typeof(INotificationSender)).ImplementationType!;
            services.AddScoped(registered);
            services.AddScoped(provider => wrap((INotificationSender)provider.GetRequiredService(registered)));
        }));

    private sealed class Recipients(Guid goneUser) : IRecipientDirectory
    {
        public Task<string> EmailOfAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult(userId == goneUser ? GoneAddress : $"{userId:N}@{MailpitFixture.TakenDomain}");
    }

    /// <summary>Sends for real, then does something before the delivery can mark the row.</summary>
    private sealed class AfterSending(INotificationSender inner, Guid notificationId, Action then) : INotificationSender
    {
        public async Task SendAsync(Notification notification, string address, CancellationToken cancellationToken)
        {
            await inner.SendAsync(notification, address, cancellationToken);
            if (notification.Id == notificationId)
            {
                then();
            }
        }
    }
}
