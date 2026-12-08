using System.Net;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Audit.Infrastructure;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Banking.Web.Cleanup;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;

namespace Banking.IntegrationTests;

/// <summary>
/// Retention (5.7): each module's cleanup jobs remove what has outlived its use, in batches, and nothing else. Rows are
/// written straight into the tables with the ages a test needs, as the application role, which may do that.
/// </summary>
public sealed class CleanupTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static DateTimeOffset Ago(TimeSpan age) => DateTimeOffset.UtcNow - age;

    [Fact]
    public async Task A_published_outbox_row_goes_after_seven_days_and_a_waiting_one_never_does()
    {
        var old = await OutboxRowAsync("ledger", publishedAt: Ago(TimeSpan.FromDays(8)));
        var recent = await OutboxRowAsync("ledger", publishedAt: Ago(TimeSpan.FromDays(6)));
        var waiting = await OutboxRowAsync("ledger", publishedAt: null, occurredAt: Ago(TimeSpan.FromDays(30)));

        await RunAsync(api);

        (await ExistsAsync("ledger.outbox", "id", old)).ShouldBeFalse();
        (await ExistsAsync("ledger.outbox", "id", recent)).ShouldBeTrue();
        (await ExistsAsync("ledger.outbox", "id", waiting)).ShouldBeTrue();
    }

    [Fact]
    public async Task Rows_go_in_batches_until_none_is_left()
    {
        await using var host = api.WithWebHostBuilder(builder => builder.UseSetting("Cleanup:BatchSize", "2"));
        var old = new List<Guid>();
        for (var row = 0; row < 5; row++)
        {
            old.Add(await OutboxRowAsync("transfers", publishedAt: Ago(TimeSpan.FromDays(8))));
        }

        var removed = await RunAsync(host);

        removed["transfers.outbox"].ShouldBe(5);
        foreach (var id in old)
        {
            (await ExistsAsync("transfers.outbox", "id", id)).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task A_handled_inbox_row_goes_after_thirty_days()
    {
        var old = await InboxRowAsync("audit", handledAt: Ago(TimeSpan.FromDays(31)));
        var recent = await InboxRowAsync("audit", handledAt: Ago(TimeSpan.FromDays(29)));
        var otherModule = await InboxRowAsync("notifications", handledAt: Ago(TimeSpan.FromDays(31)));

        await RunAsync(api);

        (await ExistsAsync("audit.inbox", "message_id", old)).ShouldBeFalse();
        (await ExistsAsync("audit.inbox", "message_id", recent)).ShouldBeTrue();
        (await ExistsAsync("notifications.inbox", "message_id", otherModule)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_completed_idempotency_key_goes_after_a_day()
    {
        var old = await IdempotencyKeyAsync(createdAt: Ago(TimeSpan.FromHours(26)), completedAt: Ago(TimeSpan.FromHours(25)));
        var recent = await IdempotencyKeyAsync(createdAt: Ago(TimeSpan.FromHours(24)), completedAt: Ago(TimeSpan.FromHours(23)));

        await RunAsync(api);

        (await ExistsAsync("idempotency.requests", "key", old)).ShouldBeFalse();
        (await ExistsAsync("idempotency.requests", "key", recent)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_key_whose_request_never_finished_is_given_back_after_ten_minutes_and_a_retry_runs_again()
    {
        var logs = new CapturedLogs();
        await using var host = api.WithWebHostBuilder(logs.Install);
        using var http = host.CreateClient();
        var client = new BankingClient(http, http);
        var before = (await client.ListAccountsAsync()).Length;

        // A request that opened an account and whose process died before it recorded the outcome: the key stays claimed,
        // with no response, as the filter leaves it. Eleven minutes ago.
        var key = $"abandoned-{Guid.NewGuid():N}";
        using (var first = await client.PostAccountAsync(idempotencyKey: key))
        {
            first.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        await SqlAsync(
            "UPDATE idempotency.requests SET status_code = NULL, content_type = NULL, response_body = NULL, completed_at = NULL, created_at = @created WHERE key = @key",
            ("created", Ago(TimeSpan.FromMinutes(11))),
            ("key", key));
        var stillRunning = await IdempotencyKeyAsync(createdAt: Ago(TimeSpan.FromMinutes(9)), completedAt: null);
        using (var refused = await client.PostAccountAsync(idempotencyKey: key))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        }

        await RunAsync(host);

        (await ExistsAsync("idempotency.requests", "key", stillRunning)).ShouldBeTrue();
        (await ExistsAsync("idempotency.requests", "key", key)).ShouldBeFalse();
        logs.Events.ShouldContain(logEvent => logEvent.MessageTemplate.Text.StartsWith("Gave back {Count} Idempotency-Key(s)", StringComparison.Ordinal));

        // The key is free, and the retry runs the request again: a second account. Decided in 5.7 with this price. A transfer
        // or a deposit works out its id from the key, so its retry finds what was done (ForgottenIdempotencyKeyTests).
        using (var retried = await client.PostAccountAsync(idempotencyKey: key))
        {
            retried.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        (await client.ListAccountsAsync()).Length.ShouldBe(before + 2);
    }

    [Fact]
    public async Task A_session_goes_thirty_days_after_it_ended_with_its_refresh_tokens()
    {
        var revokedLongAgo = await SessionAsync(startedAt: Ago(TimeSpan.FromDays(40)), revokedAt: Ago(TimeSpan.FromDays(31)));
        var revokedLately = await SessionAsync(startedAt: Ago(TimeSpan.FromDays(40)), revokedAt: Ago(TimeSpan.FromDays(29)));

        // Never revoked, but past its absolute lifetime (30 days): it ended 31 days ago.
        var expiredLongAgo = await SessionAsync(startedAt: Ago(TimeSpan.FromDays(61)), revokedAt: null);
        var expiredLately = await SessionAsync(startedAt: Ago(TimeSpan.FromDays(59)), revokedAt: null);

        await RunAsync(api);

        (await ExistsAsync("identity.sessions", "id", revokedLongAgo)).ShouldBeFalse();
        (await ExistsAsync("identity.refresh_tokens", "session_id", revokedLongAgo)).ShouldBeFalse();
        (await ExistsAsync("identity.sessions", "id", expiredLongAgo)).ShouldBeFalse();
        (await ExistsAsync("identity.sessions", "id", revokedLately)).ShouldBeTrue();
        (await ExistsAsync("identity.refresh_tokens", "session_id", revokedLately)).ShouldBeTrue();
        (await ExistsAsync("identity.sessions", "id", expiredLately)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_table_that_cannot_be_cleaned_does_not_keep_the_others_from_being_cleaned()
    {
        var old = await OutboxRowAsync("identity", publishedAt: Ago(TimeSpan.FromDays(8)));

        await api.AsOwnerAsync("ALTER TABLE notifications.inbox RENAME TO inbox_gone");
        IReadOnlyDictionary<string, int> removed;
        try
        {
            removed = await RunAsync(api);
        }
        finally
        {
            await api.AsOwnerAsync("ALTER TABLE notifications.inbox_gone RENAME TO inbox");
        }

        removed.ShouldNotContainKey("notifications.inbox");
        (await ExistsAsync("identity.outbox", "id", old)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Cleanup:BatchSize", "0")]
    [InlineData("Cleanup:OutboxRetention", "00:00:00")]
    [InlineData("Cleanup:InboxRetention", "10.00:00:00")]
    public void Wrong_settings_stop_the_application_from_starting(string key, string value)
    {
        // The last one: ten days of inbox, fourteen of dead letters. A message sent back from the dead letter queue
        // after the inbox forgot it would be handled twice.
        using var misconfigured = api.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        Should.Throw<Exception>(() => misconfigured.Services).Message.ShouldContain(key);
    }

    [Fact]
    public async Task A_dead_letter_waits_for_its_retention_and_then_the_broker_drops_it()
    {
        await using var host = api.WithWebHostBuilder(builder => builder.UseSetting("MessageConsumers:DeadLetterRetention", "00:00:01"));
        var audit = host.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>();
        await audit.DeclareAsync(Cancellation);
        var deadLetters = RabbitMqTopology.DeadLetterQueueName(RabbitMqTopology.QueueName(api.Exchange, AuditModule.ConsumerName));

        // No id: rejected at once, into the dead letter queue.
        await BrokerProbe.PublishAsync(api.RabbitMqConnectionString, api.Exchange, "tests.happened.v1", "{}", messageId: null);
        (await audit.ConsumeOnceAsync(Cancellation)).ShouldBeTrue();

        await using var connection = await new ConnectionFactory { Uri = new Uri(api.RabbitMqConnectionString) }.CreateConnectionAsync(Cancellation);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Cancellation);
        await WaitForAsync(async () => await channel.MessageCountAsync(deadLetters, Cancellation) == 1);
        await WaitForAsync(async () => await channel.MessageCountAsync(deadLetters, Cancellation) == 0);
    }

    private static Task<IReadOnlyDictionary<string, int>> RunAsync(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<CleanupRunner>().RunOnceAsync(Cancellation);

    private async Task<Guid> OutboxRowAsync(string schema, DateTimeOffset? publishedAt, DateTimeOffset? occurredAt = null)
    {
        var id = Guid.CreateVersion7();
        await SqlAsync(
            $"INSERT INTO {schema}.outbox (id, type, payload, occurred_at, published_at) VALUES (@id, 'tests.happened.v1', '{{}}', @occurred, @published)",
            ("id", id),
            ("occurred", occurredAt ?? publishedAt ?? DateTimeOffset.UtcNow),
            ("published", (object?)publishedAt ?? DBNull.Value));
        return id;
    }

    private async Task<Guid> InboxRowAsync(string schema, DateTimeOffset handledAt)
    {
        var id = Guid.CreateVersion7();
        await SqlAsync(
            $"INSERT INTO {schema}.inbox (message_id, consumer, type, handled_at) VALUES (@id, '{schema}', 'tests.happened.v1', @handled)",
            ("id", id),
            ("handled", handledAt));
        return id;
    }

    private async Task<string> IdempotencyKeyAsync(DateTimeOffset createdAt, DateTimeOffset? completedAt, string? key = null)
    {
        key ??= $"test-{Guid.NewGuid():N}";
        await SqlAsync(
            """
            INSERT INTO idempotency.requests (user_id, key, fingerprint, created_at, status_code, completed_at)
            VALUES (@user, @key, 'fingerprint', @created, @status, @completed)
            """,
            ("user", api.CustomerId),
            ("key", key),
            ("created", createdAt),
            ("status", completedAt is null ? DBNull.Value : 201),
            ("completed", (object?)completedAt ?? DBNull.Value));
        return key;
    }

    /// <summary>A session of the class's customer, with one refresh token, as Identity stores them.</summary>
    private async Task<Guid> SessionAsync(DateTimeOffset startedAt, DateTimeOffset? revokedAt)
    {
        var id = Guid.CreateVersion7();
        await SqlAsync(
            "INSERT INTO identity.sessions (id, user_id, started_at, revoked_at) VALUES (@id, @user, @started, @revoked)",
            ("id", id),
            ("user", api.CustomerId),
            ("started", startedAt),
            ("revoked", (object?)revokedAt ?? DBNull.Value));
        await SqlAsync(
            "INSERT INTO identity.refresh_tokens (id, session_id, token_hash, expires_at) VALUES (@id, @session, @hash, @expires)",
            ("id", Guid.CreateVersion7()),
            ("session", id),
            ("hash", Convert.ToHexString(Guid.NewGuid().ToByteArray()).PadRight(64, '0')),
            ("expires", startedAt + TimeSpan.FromDays(1)));
        return id;
    }

    private async Task<bool> ExistsAsync(string table, string column, object value)
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM {table} WHERE {column} = @value)", connection);
        command.Parameters.AddWithValue("value", value);
        return (bool)(await command.ExecuteScalarAsync(Cancellation))!;
    }

    private async Task SqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(Cancellation);
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
        }

        throw new ShouldAssertException("The condition never held.");
    }
}
