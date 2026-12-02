using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Banking.IntegrationTests;

/// <summary>
/// Keeps every span the API records, as an exporter would get it: after the sampler and the filters.
/// Usage: <c>api.WithWebHostBuilder(spans.Install)</c>.
/// Activity listeners are process wide, so this sees the spans of every host the test run has open; tests pick theirs
/// by trace id, which they choose themselves by sending a <c>traceparent</c>.
/// </summary>
public sealed class CapturedSpans : BaseProcessor<Activity>
{
    private readonly ConcurrentQueue<Activity> _spans = new();

    public IReadOnlyList<Activity> Spans => [.. _spans];

    public void Install(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services => services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(this)));

    /// <summary>An exporter sends only what was recorded; so does this.</summary>
    public override void OnEnd(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Recorded)
        {
            _spans.Enqueue(data);
        }
    }

    public IEnumerable<Activity> Of(ActivityTraceId trace) => Spans.Where(span => span.TraceId == trace);

    /// <summary>
    /// The one span of <paramref name="trace"/> that matches. A span is handed over when it ends, which for a request
    /// can be a moment after the client has its response.
    /// </summary>
    public async Task<Activity> SingleAsync(ActivityTraceId trace, Func<Activity, bool> which)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var found = Of(trace).Where(which).ToList();
            if (found.Count > 0)
            {
                return found.ShouldHaveSingleItem();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        }

        throw new ShouldAssertException($"No such span in trace {trace}.");
    }

    /// <summary>A new trace and the <c>traceparent</c> header that puts a request into it, as a caller's own span.</summary>
    public static (ActivityTraceId Trace, ActivitySpanId Caller, string Header) NewTrace(bool sampled = true)
    {
        var trace = ActivityTraceId.CreateRandom();
        var caller = ActivitySpanId.CreateRandom();
        return (trace, caller, $"00-{trace}-{caller}-{(sampled ? "01" : "00")}");
    }
}
