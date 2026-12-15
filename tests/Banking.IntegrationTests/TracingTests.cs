using System.Diagnostics;
using System.Net;
using Banking.Messaging;
using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Banking.Modules.Audit.Infrastructure;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Web.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.IntegrationTests;

/// <summary>
/// Traces of the real API (5.3): a request, the event it wrote to the outbox, the relay's publishing and a consumer's
/// handling are one trace, though they happen in three loops, seconds apart. Each test sends its own
/// <c>traceparent</c>, so it knows the trace id to look for. Spans are captured once, through the bank's host: activity
/// listeners are process wide, so it sees the Notifications service's spans too.
/// </summary>
public sealed class TracingTests(NotificationsServiceFactory service) : IClassFixture<NotificationsServiceFactory>
{
    private readonly BankingApiFactory _bank = service.Bank;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private string AuditQueue => RabbitMqTopology.QueueName(_bank.Exchange, AuditModule.ConsumerName);

    [Fact]
    public async Task A_request_its_event_and_a_consumer_handling_it_are_one_trace()
    {
        var spans = new CapturedSpans();
        await using var host = await StartAsync(spans);
        var (trace, caller, header) = CapturedSpans.NewTrace();

        var account = await OpenAccountAsync(host, header);

        // The request continues the caller's trace, and its database commands are inside it.
        var request = await spans.SingleAsync(trace, span => span.Kind == ActivityKind.Server);
        request.ParentSpanId.ShouldBe(caller);
        spans.Of(trace).ShouldContain(span => span.Kind == ActivityKind.Client && span.ParentSpanId == request.SpanId);

        // The outbox row remembers the request's span...
        var stored = await OutboxRowAsync(host, account);
        stored.TraceParent.ShouldBe($"00-{trace}-{request.SpanId}-01");

        await DeliverAsync(host);

        // ...the relay publishes as its child, seconds later and in another loop...
        var publish = await spans.SingleAsync(trace, span => span.Kind == ActivityKind.Producer);
        publish.ParentSpanId.ShouldBe(request.SpanId);
        publish.DisplayName.ShouldBe($"publish {_bank.Exchange}");
        publish.GetTagItem("messaging.message.id").ShouldBe(stored.Id.ToString());

        // ...and the consumer continues from the message's headers, with its own database work inside.
        var process = await spans.SingleAsync(trace, span => span.Kind == ActivityKind.Consumer);
        process.ParentSpanId.ShouldBe(publish.SpanId);
        process.DisplayName.ShouldBe($"process {AuditQueue}");
        process.Status.ShouldBe(ActivityStatusCode.Unset);
        spans.Of(trace).ShouldContain(span => span.Kind == ActivityKind.Client && span.ParentSpanId == process.SpanId);
    }

    [Fact]
    public async Task A_caller_that_does_not_record_its_trace_is_followed_but_not_recorded()
    {
        var spans = new CapturedSpans();
        await using var host = await StartAsync(spans);
        var (trace, _, header) = CapturedSpans.NewTrace(sampled: false);

        var account = await OpenAccountAsync(host, header);
        var stored = await OutboxRowAsync(host, account);
        await DeliverAsync(host);
        await MarkAsync(host, spans);

        // The trace id still travels with the event, so the logs of all three steps share it; but nothing is recorded.
        stored.TraceParent.ShouldNotBeNull().ShouldStartWith($"00-{trace}-");
        stored.TraceParent.ShouldEndWith("-00");
        spans.Of(trace).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_event_stored_outside_any_trace_starts_one_when_it_is_published()
    {
        var spans = new CapturedSpans();
        await using var host = await StartAsync(spans);

        // As a background job would store one: no request, no trace.
        Activity.Current.ShouldBeNull();
        var message = OutboxMessage.Create(AccountOpened.EventType, new AccountOpened(Guid.CreateVersion7(), _bank.CustomerId, "TRY"));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var ledger = scope.ServiceProvider.GetRequiredService<LedgerDbContext>();
            ledger.Set<OutboxMessage>().Add(message);
            await ledger.SaveChangesAsync(Cancellation);
        }

        message.TraceParent.ShouldBeNull();
        await DeliverAsync(host);

        var publish = await SpanOfMessageAsync(spans, message.Id, ActivityKind.Producer);
        publish.ParentSpanId.ShouldBe(default);
        var process = await spans.SingleAsync(publish.TraceId, span => span.Kind == ActivityKind.Consumer);
        process.ParentSpanId.ShouldBe(publish.SpanId);
    }

    [Fact]
    public async Task A_message_the_consumer_rejects_is_a_failed_span_in_the_publisher_trace()
    {
        var spans = new CapturedSpans();
        await using var host = await StartAsync(spans);
        var (trace, caller, header) = CapturedSpans.NewTrace();

        // No message id: the consumer cannot tell a second delivery from the first, and rejects it.
        await BrokerProbe.PublishAsync(
            _bank.RabbitMqConnectionString,
            _bank.Exchange,
            AccountOpened.EventType,
            "{}",
            messageId: null,
            headers: new Dictionary<string, object?> { [MessagingTelemetry.TraceParentHeader] = header });
        await DeliverAsync(host);

        var process = await spans.SingleAsync(trace, span => span.Kind == ActivityKind.Consumer);
        process.ParentSpanId.ShouldBe(caller);
        process.Status.ShouldBe(ActivityStatusCode.Error);
    }

    [Fact]
    public async Task A_message_the_handler_cannot_read_is_a_failed_span_too()
    {
        var spans = new CapturedSpans();
        await using var host = await StartAsync(spans);
        var notifications = service.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
        await notifications.DeclareAsync(Cancellation);
        var (trace, caller, header) = CapturedSpans.NewTrace();

        await BrokerProbe.PublishAsync(
            _bank.RabbitMqConnectionString,
            _bank.Exchange,
            AccountCredited.EventType,
            "not json",
            messageId: Guid.CreateVersion7().ToString(),
            headers: new Dictionary<string, object?> { [MessagingTelemetry.TraceParentHeader] = header });

        // Audit takes every event and would try this one too; it is not what this test is about.
        await BrokerProbe.PurgeAsync(_bank.RabbitMqConnectionString, _bank.Exchange, AuditQueue);
        while (await notifications.ConsumeOnceAsync(Cancellation))
        {
        }

        var process = await spans.SingleAsync(
            trace,
            span => span.Kind == ActivityKind.Consumer && span.DisplayName == $"process {RabbitMqTopology.QueueName(_bank.Exchange, NotificationsModule.ConsumerName)}");
        process.ParentSpanId.ShouldBe(caller);
        process.Status.ShouldBe(ActivityStatusCode.Error);

        // The type of the failure only: the message, which could hold anything, stays in the masked log.
        process.StatusDescription.ShouldBe("UnreadableMessageException");
    }

    [Fact]
    public async Task Every_failed_delivery_of_a_message_is_a_failed_span_in_its_trace()
    {
        var spans = new CapturedSpans();
        await using var host = await StartAsync(spans);
        await using var impatient = service.WithWebHostBuilder(builder => builder.UseSetting("MessageConsumers:RetryDelay", "00:00:00.001"));
        var notifications = impatient.Services.GetRequiredService<RabbitMqConsumer<NotificationsDbContext>>();
        await notifications.DeclareAsync(Cancellation);
        using var http = host.CreateClient();
        var account = await new BankingClient(http, http).OpenAccountAsync();
        var (trace, _, header) = CapturedSpans.NewTrace();

        using var teller = _bank.CreateTellerClient();
        teller.DefaultRequestHeaders.Add("traceparent", header);
        using (var deposited = await new BankingClient(http, teller).DepositAsync(account.Id, 250m))
        {
            deposited.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        // Notifications loses its table, as if its database were broken: every delivery of the credit fails.
        await NotificationsSqlAsync("ALTER TABLE notifications.notifications RENAME TO notifications_gone");
        try
        {
            await DeliverAsync(host);
            while (await notifications.ConsumeOnceAsync(Cancellation))
            {
            }
        }
        finally
        {
            await NotificationsSqlAsync("ALTER TABLE notifications.notifications_gone RENAME TO notifications");
        }

        // One span per delivery, each a failure, all in the deposit's trace; then the queue set the message aside.
        var queue = $"process {RabbitMqTopology.QueueName(_bank.Exchange, NotificationsModule.ConsumerName)}";
        await spans.SingleAsync(trace, span => span.Kind == ActivityKind.Producer && span.GetTagItem("messaging.rabbitmq.destination.routing_key") as string == AccountCredited.EventType);
        var deliveries = spans.Of(trace).Where(span => span.DisplayName == queue).ToList();
        deliveries.Count.ShouldBe(RabbitMqTopology.MaxDeliveries);
        deliveries.ShouldAllBe(span => span.Status == ActivityStatusCode.Error);
    }

    [Fact]
    public async Task A_message_the_broker_refuses_is_a_failed_publishing_span()
    {
        var spans = new CapturedSpans();
        // No wait before the next attempt (5.8), so the next round tries the refused message again.
        await using var host = await StartAsync(spans, builder => builder.UseSetting("OutboxRelay:RetryDelay", "00:00:00"));
        await DeliverAsync(host);
        var (trace, _, header) = CapturedSpans.NewTrace();
        await OpenAccountAsync(host, header);

        await using (await BrokerProbe.RefuseEverythingAsync(_bank.RabbitMqConnectionString, _bank.Exchange))
        {
            await Should.ThrowAsync<Exception>(() => DeliverAsync(host));
        }

        var refused = await spans.SingleAsync(trace, span => span.Kind == ActivityKind.Producer);
        refused.Status.ShouldBe(ActivityStatusCode.Error);

        // The next round publishes it, in the same trace again.
        await DeliverAsync(host);
        (await spans.SingleAsync(trace, span => span.Kind == ActivityKind.Producer && span.Status == ActivityStatusCode.Unset)).ParentSpanId.ShouldBe(refused.ParentSpanId);
    }

    [Fact]
    public async Task Health_probes_are_not_traced_and_neither_is_their_database_check()
    {
        var spans = new CapturedSpans();
        await using var host = await StartAsync(spans);
        var (trace, _, header) = CapturedSpans.NewTrace();

        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Add("traceparent", header);
        using var ready = await http.GetAsync("/health/ready", Cancellation);
        ready.StatusCode.ShouldBe(HttpStatusCode.OK);
        await MarkAsync(host, spans);

        spans.Of(trace).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_database_command_made_for_no_request_and_no_message_is_not_traced()
    {
        var spans = new CapturedSpans();
        await using var host = await StartAsync(spans);

        // The relays and the recovery job ask the database every second; an empty round is just that.
        await DeliverAsync(host);
        await MarkAsync(host, spans);

        // The sampler is the same in every host of the test run, so this holds for every span seen.
        spans.Spans.ShouldNotContain(span => span.Kind == ActivityKind.Client && span.ParentSpanId == default);
    }

    [Fact]
    public async Task Traces_and_metrics_go_over_otlp_when_an_endpoint_is_configured()
    {
        await using var receiver = await OtlpReceiver.StartAsync();
        await using var host = _bank.WithWebHostBuilder(builder => builder
            .UseSetting(BankingLogging.OtlpEndpointKey, receiver.Endpoint)
            .UseSetting("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf")
            .UseSetting("OTEL_BSP_SCHEDULE_DELAY", "100")
            .UseSetting("OTEL_METRIC_EXPORT_INTERVAL", "100"));
        using var http = host.CreateClient();

        using var response = await http.GetAsync("/accounts", Cancellation);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        // While the host is alive: the exporters send in batches, every 100 ms here.
        var traces = await ReceivedAsync(receiver, "/v1/traces", "GET accounts");
        var metrics = await ReceivedAsync(receiver, "/v1/metrics", "http.server.request.duration");
        traces.ShouldContain("banking-api");
        metrics.ShouldContain("banking-api");

        // The same instance as the logs' (LoggingTests), so a receiver shows one service, not two.
        traces.ShouldContain(BankingLogging.ServiceInstanceId);
        metrics.ShouldContain(BankingLogging.ServiceInstanceId);
    }

    private async Task<WebApplicationFactory<Program>> StartAsync(CapturedSpans spans, Action<IWebHostBuilder>? configure = null)
    {
        var host = _bank.WithWebHostBuilder(builder =>
        {
            spans.Install(builder);
            configure?.Invoke(builder);
        });

        // From here on the broker keeps every event for the Audit consumer.
        await host.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>().DeclareAsync(Cancellation);
        return host;
    }

    private static async Task<AccountDto> OpenAccountAsync(WebApplicationFactory<Program> host, string traceParent)
    {
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Add("traceparent", traceParent);
        return await new BankingClient(http, http).OpenAccountAsync();
    }

    private static async Task<OutboxMessage> OutboxRowAsync(WebApplicationFactory<Program> host, AccountDto account)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var opened = await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Set<OutboxMessage>().AsNoTracking()
            .Where(message => message.Type == AccountOpened.EventType)
            .ToListAsync(Cancellation);
        return opened.Single(message => message.Payload.Contains(account.Id.ToString(), StringComparison.Ordinal));
    }

    /// <summary>As the owner of the table: the application role may not rename it.</summary>
    private Task NotificationsSqlAsync(string sql) => service.AsOwnerAsync(sql);

    /// <summary>One round of the Ledger's relay, then the Audit consumer until its queue is empty.</summary>
    private static async Task DeliverAsync(WebApplicationFactory<Program> host)
    {
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OutboxRelay<LedgerDbContext>>().RunOnceAsync(Cancellation);
        }

        var consumer = host.Services.GetRequiredService<RabbitMqConsumer<AuditDbContext>>();
        while (await consumer.ConsumeOnceAsync(Cancellation))
        {
        }
    }

    /// <summary>
    /// A request in a trace of its own, waited for: spans are handed over as they end, so once this one is here, the
    /// spans of everything the test did before it would be here too.
    /// </summary>
    private static async Task MarkAsync(WebApplicationFactory<Program> host, CapturedSpans spans)
    {
        var (trace, _, header) = CapturedSpans.NewTrace();
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Add("traceparent", header);
        using var response = await http.GetAsync("/accounts", Cancellation);
        await spans.SingleAsync(trace, span => span.Kind == ActivityKind.Server);
    }

    private static async Task<Activity> SpanOfMessageAsync(CapturedSpans spans, Guid id, ActivityKind kind)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var found = spans.Spans.FirstOrDefault(span => span.Kind == kind && span.GetTagItem("messaging.message.id") as string == id.ToString());
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
        }

        throw new ShouldAssertException($"No {kind} span for message {id}.");
    }

    private static async Task<string> ReceivedAsync(OtlpReceiver receiver, string path, string containing)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var body = receiver.Received.Where(item => item.Path == path).Select(item => item.Body).FirstOrDefault(text => text.Contains(containing, StringComparison.Ordinal));
            if (body is not null)
            {
                return body;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
        }

        throw new ShouldAssertException($"Nothing with '{containing}' arrived at {path}.");
    }
}
