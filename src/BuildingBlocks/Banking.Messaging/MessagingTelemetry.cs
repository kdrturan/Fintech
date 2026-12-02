using System.Diagnostics;
using System.Text;
using Banking.Messaging.Outbox;
using RabbitMQ.Client;

namespace Banking.Messaging;

/// <summary>
/// Carries a trace across the outbox and the broker. An event is published seconds after the request that caused it,
/// by another loop, and handled in another module; without this, each of the three would start a trace of its own.
/// <list type="number">
/// <item>The outbox row keeps the trace its change was made in (<see cref="OutboxMessage.TraceParent"/>).</item>
/// <item>The relay publishes inside a span that continues that trace, and puts the span into the message's headers.</item>
/// <item>The consumer handles the message inside a span that continues from those headers.</item>
/// </list>
/// The spans are only recorded when the application listens to <see cref="SourceName"/>.
/// </summary>
public static class MessagingTelemetry
{
    public const string SourceName = "Banking.Messaging";

    /// <summary>The W3C Trace Context header, the same one HTTP uses.</summary>
    public const string TraceParentHeader = "traceparent";

    private static readonly ActivitySource Source = new(SourceName);

    /// <summary>The trace the calling code runs in, as a W3C <c>traceparent</c>; null outside any trace.</summary>
    internal static string? CurrentTraceParent() =>
        Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current.Id : null;

    /// <summary>
    /// The span of publishing <paramref name="message"/>, a child of the change that wrote it. A message stored outside
    /// any trace (by a background job) starts a trace of its own here.
    /// </summary>
    internal static Activity? StartPublish(OutboxMessage message, string exchange)
    {
        var activity = Source.StartActivity($"publish {exchange}", ActivityKind.Producer, Parent(message.TraceParent));
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("messaging.system", "rabbitmq");
            activity.SetTag("messaging.operation.type", "send");
            activity.SetTag("messaging.destination.name", exchange);
            activity.SetTag("messaging.rabbitmq.destination.routing_key", message.Type);
            activity.SetTag("messaging.message.id", message.Id.ToString());
        }

        return activity;
    }

    /// <summary>The span of handling a delivered message, a child of the span that published it.</summary>
    internal static Activity? StartProcess(IReadOnlyBasicProperties properties, string queue)
    {
        var activity = Source.StartActivity($"process {queue}", ActivityKind.Consumer, Parent(ReadTraceParent(properties)));
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("messaging.system", "rabbitmq");
            activity.SetTag("messaging.operation.type", "process");
            activity.SetTag("messaging.destination.subscription.name", queue);
            activity.SetTag("messaging.rabbitmq.destination.routing_key", properties.Type);
            activity.SetTag("messaging.message.id", properties.MessageId);
        }

        return activity;
    }

    /// <summary>
    /// Marks the span as failed. Only the exception's type goes into the trace, never its message: traces do not pass
    /// through the log masking, and the log event of the same failure, with the same trace id, has the details.
    /// </summary>
    internal static void Failed(Activity? activity, Exception exception) => Failed(activity, exception.GetType().Name);

    internal static void Failed(Activity? activity, string reason) => activity?.SetStatus(ActivityStatusCode.Error, reason);

    /// <summary>
    /// The context to continue from, or none: a missing or malformed <c>traceparent</c> starts a new trace rather than
    /// failing the message. <c>isRemote</c>, because the context comes from outside this process's memory.
    /// </summary>
    private static ActivityContext Parent(string? traceParent) =>
        ActivityContext.TryParse(traceParent, traceState: null, isRemote: true, out var parent) ? parent : default;

    /// <summary>A string header is sent as text and comes back from the broker as bytes.</summary>
    private static string? ReadTraceParent(IReadOnlyBasicProperties properties) =>
        properties.Headers?.TryGetValue(TraceParentHeader, out var value) == true && value is byte[] bytes
            ? Encoding.UTF8.GetString(bytes)
            : null;
}
