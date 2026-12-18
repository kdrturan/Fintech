using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Banking.Web.Health;

/// <summary>
/// The readiness checks as a metric. <c>/health/ready</c> answers a load balancer and is then forgotten; an alarm needs to
/// know for how long a dependency has been missing. ASP.NET Core runs the checks every 30 seconds and hands the result here.
/// </summary>
public sealed class HealthMetrics : IHealthCheckPublisher
{
    public const string MeterName = "Banking.Health";

    public const string Healthy = "banking.health.healthy";

    /// <summary>The check, by its name: <c>postgresql</c>, <c>rabbitmq</c>, <c>valkey</c>, <c>signing-keys</c>.</summary>
    public const string CheckTag = "banking.health.check";

    private readonly ConcurrentDictionary<string, int> _healthy = new();

    public HealthMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);

        // Degraded counts as 0 too: the instance takes requests, but the dependency is missing. Which one matters how much
        // is for the alarm to say, and it knows the name.
        meters.Create(MeterName).CreateObservableGauge(
            Healthy,
            () => _healthy.Select(pair => new Measurement<int>(pair.Value, new KeyValuePair<string, object?>(CheckTag, pair.Key))),
            description: "1 if the instance reached this dependency at its last look, 0 if not.");
    }

    public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        foreach (var (name, entry) in report.Entries)
        {
            _healthy[name] = entry.Status == HealthStatus.Healthy ? 1 : 0;
        }

        return Task.CompletedTask;
    }
}
