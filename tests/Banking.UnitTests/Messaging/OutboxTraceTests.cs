using System.Diagnostics;
using Banking.Messaging.Outbox;

namespace Banking.UnitTests.Messaging;

/// <summary>An outbox message remembers the trace of the code that wrote it, so that its publishing can continue it.</summary>
public sealed class OutboxTraceTests
{
    private sealed record Happened(int Number);

    [Fact]
    public void A_message_written_inside_a_trace_keeps_its_traceparent()
    {
        using var request = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start();

        var message = OutboxMessage.Create("tests.happened.v1", new Happened(1));

        message.TraceParent.ShouldBe(request.Id);

        // Version, trace, span, flags. .NET 10 sets flag 02 on a trace id it made up itself (W3C Trace Context level 2:
        // "the trace id is random"); 01 would mean "recorded".
        message.TraceParent.ShouldStartWith($"00-{request.TraceId}-{request.SpanId}-");
    }

    [Fact]
    public void A_message_written_outside_any_trace_has_none()
    {
        Activity.Current.ShouldBeNull();

        OutboxMessage.Create("tests.happened.v1", new Happened(1)).TraceParent.ShouldBeNull();
    }

    [Fact]
    public void An_id_in_the_old_hierarchical_format_is_not_kept()
    {
        // Not a traceparent: the consumer could not continue from it.
        using var legacy = new Activity("legacy").SetIdFormat(ActivityIdFormat.Hierarchical).Start();

        OutboxMessage.Create("tests.happened.v1", new Happened(1)).TraceParent.ShouldBeNull();
    }
}
