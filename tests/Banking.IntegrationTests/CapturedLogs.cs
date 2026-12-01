using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;

namespace Banking.IntegrationTests;

/// <summary>
/// A Serilog sink that keeps every event the API writes, after the masking, as a console or OTLP sink would get it.
/// Usage: <c>api.WithWebHostBuilder(logs.Install)</c>; the logger picks up sinks registered in the services.
/// </summary>
public sealed class CapturedLogs : ILogEventSink
{
    public const string RequestSource = "Serilog.AspNetCore.RequestLoggingMiddleware";

    private readonly ConcurrentQueue<LogEvent> _events = new();

    public IReadOnlyList<LogEvent> Events => [.. _events];

    public void Install(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services => services.AddSingleton<ILogEventSink>(this));

    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);

    /// <summary>
    /// The completion event of the request to <paramref name="path"/>. It is written after the response has gone out,
    /// so the client may have its response a moment before the event is here.
    /// </summary>
    public async Task<LogEvent> RequestAsync(string path)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var found = Requests(path).SingleOrDefault();
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        }

        throw new ShouldAssertException($"No request event for {path}.");
    }

    public IEnumerable<LogEvent> Requests(string path) =>
        Events.Where(logEvent => Text(logEvent, "SourceContext") == RequestSource && Text(logEvent, "RequestPath") == path);

    /// <summary>The value of a scalar property, or null when the event has no such property.</summary>
    public static object? Value(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var value) ? ((ScalarValue)value).Value : null;

    public static string? Text(LogEvent logEvent, string name) => Value(logEvent, name) as string;

    /// <summary>Everything a sink could write of the event: the message and every property.</summary>
    public static string Everything(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        return string.Join(
            " | ",
            logEvent.Properties.Select(property => $"{property.Key}={property.Value}").Prepend(logEvent.RenderMessage(CultureInfo.InvariantCulture)));
    }
}
