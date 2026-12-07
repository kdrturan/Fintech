using System.Net;
using System.Net.Http.Json;
using Banking.Messaging;
using Banking.Messaging.Operations;
using Banking.Messaging.Outbox;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Banking.Ops;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.IntegrationTests;

/// <summary>
/// A message the broker keeps refusing (5.8): counted, set aside after the last attempt so the ones behind it go out,
/// and given back to the relay by an operator once the cause is fixed. A broker that cannot be reached counts nothing.
/// </summary>
public sealed class OutboxSetAsideTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private readonly BankingClient _client = api.CreateBankingClient();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_message_the_broker_keeps_refusing_is_set_aside_after_five_attempts_and_the_ones_behind_it_go_out()
    {
        var rows = await WaitingRowsAsync(2);

        // No wait between attempts here, so five rounds are five attempts (the wait is the next test's).
        await using var refusing = WithPublisher(inner => new Refusing(inner, rows[0].Id), ("OutboxRelay:RetryDelay", "00:00:00"));

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await Should.ThrowAsync<MessageRefusedException>(() => RunRelayAsync(refusing));
            var refused = await RowAsync(rows[0].Id);
            refused.Attempts.ShouldBe(attempt);
            refused.FailedAt.ShouldBe(attempt == 5 ? refused.FailedAt.ShouldNotBeNull() : null);

            // A round stops at the first refusal: the message behind it waits, in order.
            (await RowAsync(rows[1].Id)).PublishedAt.ShouldBeNull();
        }

        (await RowAsync(rows[0].Id)).LastError.ShouldBe("Simulated refusal.");

        // Set aside: passed by, and the next message goes out.
        await RunRelayAsync(refusing);
        (await RowAsync(rows[1].Id)).PublishedAt.ShouldNotBeNull();
        (await RowAsync(rows[0].Id)).Attempts.ShouldBe(5);

        await using var scope = api.Services.CreateAsyncScope();
        var relay = scope.ServiceProvider.GetRequiredService<OutboxRelay<TransfersDbContext>>();
        (await relay.SetAsideAsync(Cancellation)).ShouldBe(1);
        (await relay.OldestWaitingAsync(Cancellation)).ShouldBeNull();
    }

    [Fact]
    public async Task A_refused_message_waits_longer_after_every_refusal_and_the_ones_behind_it_go_out_meanwhile()
    {
        var rows = await WaitingRowsAsync(2);
        await using var refusing = WithPublisher(inner => new Refusing(inner, rows[0].Id), ("OutboxRelay:RetryDelay", "00:01:00"));

        await Should.ThrowAsync<MessageRefusedException>(() => RunRelayAsync(refusing));
        var refused = await RowAsync(rows[0].Id);
        refused.Attempts.ShouldBe(1);
        refused.NextAttemptAt.ShouldNotBeNull().ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddSeconds(50));

        // It is left alone for its minute, and the message behind it does not wait for it.
        await RunRelayAsync(refusing);
        (await RowAsync(rows[0].Id)).Attempts.ShouldBe(1);
        (await RowAsync(rows[1].Id)).PublishedAt.ShouldNotBeNull();

        // Still waiting, not set aside: the age of what waits counts it.
        await using var scope = api.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<OutboxRelay<TransfersDbContext>>().OldestWaitingAsync(Cancellation)).ShouldNotBeNull();
        await OutboxRelease.ReleaseAsync(api.ConnectionString, "transfers", null, Cancellation);
        await RunRelayAsync(api);
    }

    [Fact]
    public async Task A_nack_from_the_real_broker_counts_as_an_attempt()
    {
        var row = (await WaitingRowsAsync(1)).Single();

        await using (await BrokerProbe.RefuseEverythingAsync(api.RabbitMqConnectionString, api.Exchange))
        {
            await Should.ThrowAsync<MessageRefusedException>(() => RunRelayAsync(api));
        }

        var refused = await RowAsync(row.Id);
        refused.Attempts.ShouldBe(1);
        refused.LastError.ShouldBe("The broker refused the message (nack).");

        // It would wait five seconds for its next attempt; given back, it goes out now.
        await OutboxRelease.ReleaseAsync(api.ConnectionString, "transfers", row.Id, Cancellation);
        await RunRelayAsync(api);
        (await RowAsync(row.Id)).PublishedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task While_the_broker_cannot_be_reached_no_attempt_is_counted()
    {
        var row = (await WaitingRowsAsync(1)).Single();
        await using var offline = api.WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:RabbitMq", "amqp://banking:banking@127.0.0.1:1/"));

        for (var round = 0; round < 6; round++)
        {
            await Should.ThrowAsync<Exception>(() => RunRelayAsync(offline));
        }

        var waiting = await RowAsync(row.Id);
        waiting.Attempts.ShouldBe(0);
        waiting.FailedAt.ShouldBeNull();
        await RunRelayAsync(api);
    }

    [Fact]
    public async Task An_operator_gives_a_message_set_aside_back_to_the_relay_and_it_goes_out()
    {
        var rows = await WaitingRowsAsync(2);
        await using (var refusing = WithPublisher(inner => new Refusing(inner, rows[0].Id, rows[1].Id), ("OutboxRelay:MaxAttempts", "1"), ("OutboxRelay:RetryDelay", "00:00:00")))
        {
            await Should.ThrowAsync<MessageRefusedException>(() => RunRelayAsync(refusing));
            await Should.ThrowAsync<MessageRefusedException>(() => RunRelayAsync(refusing));
        }

        (await RowAsync(rows[0].Id)).FailedAt.ShouldNotBeNull();
        (await RowAsync(rows[1].Id)).FailedAt.ShouldNotBeNull();

        // Only the one asked for; the other stays set aside.
        (await OutboxRelease.ReleaseAsync(api.ConnectionString, "transfers", rows[0].Id, Cancellation)).ShouldBe(1);
        var released = await RowAsync(rows[0].Id);
        released.FailedAt.ShouldBeNull();
        released.Attempts.ShouldBe(0);
        released.LastError.ShouldBeNull();

        await RunRelayAsync(api);
        (await RowAsync(rows[0].Id)).PublishedAt.ShouldNotBeNull();
        (await RowAsync(rows[1].Id)).PublishedAt.ShouldBeNull();

        // The rest of the module's, through the command line.
        using var output = new StringWriter();
        var exit = await OpsCommands.RunAsync(["outbox", "release", "transfers"], Settings(), output, Cancellation);
        exit.ShouldBe(0);
        output.ToString().ShouldContain("1 message(s) of transfers.outbox given back to the relay.");
        await RunRelayAsync(api);
        (await RowAsync(rows[1].Id)).PublishedAt.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("outbox", "release")]
    [InlineData("outbox", "release", "transfers", "--message", "not-a-guid")]
    [InlineData("outbox", "forget", "transfers")]
    public async Task A_command_the_tool_does_not_know_shows_how_to_use_it(params string[] args)
    {
        using var output = new StringWriter();

        (await OpsCommands.RunAsync(args, Settings(), output, Cancellation)).ShouldBe(2);
        output.ToString().ShouldContain("Usage:");
    }

    [Fact]
    public async Task Without_its_setting_the_tool_says_which_one_and_does_nothing()
    {
        using var output = new StringWriter();

        (await OpsCommands.RunAsync(["outbox", "release", "transfers"], _ => null, output, Cancellation)).ShouldBe(2);
        output.ToString().ShouldContain("Set ConnectionStrings__Banking.");
    }

    [Fact]
    public async Task Only_a_schema_name_can_be_a_module()
    {
        // The module becomes part of the SQL: anything that is not a plain schema name is refused before it gets there.
        await Should.ThrowAsync<ArgumentException>(() =>
            OutboxRelease.ReleaseAsync(api.ConnectionString, "transfers\".outbox; DROP TABLE x; --", null, Cancellation));
    }

    [Fact]
    public async Task The_messages_set_aside_are_a_metric_and_the_oldest_waiting_age_leaves_them_out()
    {
        var row = (await WaitingRowsAsync(1)).Single();
        await using var host = WithPublisher(
            inner => new Refusing(inner, row.Id),
            ("OutboxRelay:MaxAttempts", "1"),
            ("OutboxRelay:Enabled", "true"),
            ("OutboxRelay:Interval", "00:00:00.1"));
        using var setAside = Meters.Collect<int>(host.Services, MessagingMetrics.MeterName, MessagingMetrics.SetAside);
        using var age = Meters.Collect<double>(host.Services, MessagingMetrics.MeterName, MessagingMetrics.OldestWaitingAge);

        (await Meters.ObserveAsync(setAside, count => count == 1, Transfers)).ShouldBe(1);
        (await Meters.ObserveAsync(age, seconds => seconds == 0, Transfers)).ShouldBe(0);

        await OutboxRelease.ReleaseAsync(api.ConnectionString, "transfers", row.Id, Cancellation);
    }

    private static bool Transfers(IReadOnlyDictionary<string, object?> tags) => (string?)tags[MessagingMetrics.ModuleTag] == "transfers";

    private Func<string, string?> Settings() =>
        name => name == "ConnectionStrings__Banking" ? api.ConnectionString : null;

    private static async Task RunRelayAsync(WebApplicationFactory<Program> host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxRelay<TransfersDbContext>>().RunOnceAsync(Cancellation);
    }

    /// <summary>Completed transfers, each leaving one waiting message in the Transfers outbox, oldest first.</summary>
    private async Task<List<OutboxMessage>> WaitingRowsAsync(int count)
    {
        // Whatever earlier tests of the class left waiting or set aside goes out first, so the new rows are the oldest
        // waiting and the only ones refused.
        await OutboxRelease.ReleaseAsync(api.ConnectionString, "transfers", null, Cancellation);
        await RunRelayAsync(api);
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            using var response = await _client.TransferAsync(ahmet.Id, ayse.Id, 1m);
            response.StatusCode.ShouldBe(HttpStatusCode.Created);
            ids.Add((await response.Content.ReadFromJsonAsync<TransferDto>(Cancellation))!.Id);
        }

        await using var scope = api.Services.CreateAsyncScope();
        var waiting = await scope.ServiceProvider.GetRequiredService<TransfersDbContext>().Outbox.AsNoTracking()
            .Where(row => row.PublishedAt == null && row.FailedAt == null)
            .OrderBy(row => row.Id)
            .ToListAsync(Cancellation);
        return [.. waiting.Where(row => ids.Any(id => row.Payload.Contains(id.ToString(), StringComparison.Ordinal)))];
    }

    private async Task<OutboxMessage> RowAsync(Guid id)
    {
        await using var scope = api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TransfersDbContext>().Outbox.AsNoTracking().SingleAsync(row => row.Id == id, Cancellation);
    }

    /// <summary>The same API and database, with the broker publisher wrapped in a test double.</summary>
    private WebApplicationFactory<Program> WithPublisher(
        Func<IOutboxPublisher<TransfersDbContext>, IOutboxPublisher<TransfersDbContext>> wrap,
        params (string Key, string Value)[] settings) =>
        api.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services =>
            {
                var original = services.Single(descriptor => descriptor.ServiceType == typeof(IOutboxPublisher<TransfersDbContext>));
                var implementation = original.ImplementationType!;
                services.Remove(original);
                services.Add(new ServiceDescriptor(implementation, implementation, original.Lifetime));
                services.Add(new ServiceDescriptor(
                    typeof(IOutboxPublisher<TransfersDbContext>),
                    provider => wrap((IOutboxPublisher<TransfersDbContext>)provider.GetRequiredService(implementation)),
                    original.Lifetime));
            });
        });

    /// <summary>The broker, refusing these messages every time, as it would refuse one it cannot take.</summary>
    private sealed class Refusing(IOutboxPublisher<TransfersDbContext> inner, params Guid[] refused) : IOutboxPublisher<TransfersDbContext>
    {
        public Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken) =>
            refused.Contains(message.Id)
                ? throw new MessageRefusedException("Simulated refusal.")
                : inner.PublishAsync(message, cancellationToken);
    }
}
