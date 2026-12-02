using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace Banking.IntegrationTests;

/// <summary>
/// Reads one host's metrics. <see cref="MetricCollector{T}"/> listens to the meters that host's factory made, so the hosts
/// of other test classes, running at the same time, do not add to the numbers.
/// </summary>
internal static class Meters
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public static MetricCollector<T> Collect<T>(IServiceProvider services, string meter, string instrument)
        where T : struct =>
        new(services.GetRequiredService<IMeterFactory>(), meter, instrument);

    /// <summary>
    /// Reads a gauge until it shows what the test waits for. A gauge has no events to wait on: it is read when metrics
    /// are collected, which <see cref="MetricCollector{T}.RecordObservableInstruments"/> does here.
    /// </summary>
    public static async Task<T> ObserveAsync<T>(MetricCollector<T> gauge, Func<T, bool> until, Func<IReadOnlyDictionary<string, object?>, bool>? which = null)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(gauge);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            gauge.RecordObservableInstruments();
            var last = gauge.GetMeasurementSnapshot(clear: true).LastOrDefault(measurement => which?.Invoke(measurement.Tags) ?? true);
            if (last is not null && until(last.Value))
            {
                return last.Value;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
        }

        throw new ShouldAssertException($"{gauge.Instrument?.Name} never showed what the test waited for.");
    }

    /// <summary>Reads a gauge until it has no value at all.</summary>
    public static async Task NoValueAsync<T>(MetricCollector<T> gauge)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(gauge);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            gauge.RecordObservableInstruments();
            if (gauge.GetMeasurementSnapshot(clear: true).Count == 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
        }

        throw new ShouldAssertException($"{gauge.Instrument?.Name} kept a value.");
    }
}
