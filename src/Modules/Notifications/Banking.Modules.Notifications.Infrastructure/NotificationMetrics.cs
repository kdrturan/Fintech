using System.Diagnostics.Metrics;

namespace Banking.Modules.Notifications.Infrastructure;

/// <summary>
/// Do customers still get their e-mails? <see cref="OldestWaitingAge"/> answers it, whatever the reason: an unreachable
/// mail server counts no failure, so only the waiting shows it. No user and no notification id in the tags.
/// </summary>
public sealed class NotificationMetrics
{
    public const string MeterName = "Banking.Notifications";

    public const string DeliveredCount = "banking.notifications.delivered";

    public const string FailedCount = "banking.notifications.failed";

    public const string OldestWaitingAge = "banking.notifications.oldest_waiting_age";

    public const string SetAside = "banking.notifications.set_aside";

    /// <summary>Why an attempt failed: the mail server's code, such as <c>RecipientNotAccepted 550</c>, or an exception type.</summary>
    public const string ReasonTag = "error.type";

    private readonly Counter<long> _delivered;
    private readonly Counter<long> _failed;
    private readonly TimeProvider _time;
    private volatile Measured? _measured;

    public NotificationMetrics(IMeterFactory meters, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _time = time;

        var meter = meters.Create(MeterName);
        _delivered = meter.CreateCounter<long>(DeliveredCount, unit: "{notification}", description: "Notifications the mail server took.");
        _failed = meter.CreateCounter<long>(FailedCount, unit: "{attempt}", description: "Attempts to send a notification that failed, by reason.");
        meter.CreateObservableGauge(
            OldestWaitingAge,
            ObserveAge,
            unit: "s",
            description: "How long the oldest unsent notification has waited; 0 when none waits.");
        meter.CreateObservableGauge(
            SetAside,
            () => _measured is { } measured ? [new Measurement<int>(measured.SetAside)] : Array.Empty<Measurement<int>>(),
            unit: "{notification}",
            description: "Notifications that failed too often, set aside for a person. Anything above 0 is an alarm.");
    }

    internal void Delivered() => _delivered.Add(1);

    internal void Failed(string reason) => _failed.Add(1, new KeyValuePair<string, object?>(ReasonTag, reason));

    /// <summary>What the delivery found after its round.</summary>
    internal void Waiting(DateTimeOffset? oldest, int setAside) => _measured = new Measured(oldest, setAside);

    /// <summary>Against the clock of the moment it is read, as for the outbox: a delivery that stopped shows a growing age.</summary>
    private IEnumerable<Measurement<double>> ObserveAge()
    {
        if (_measured is { } measured)
        {
            yield return new Measurement<double>(measured.Oldest is { } oldest ? Math.Max(0, (_time.GetUtcNow() - oldest).TotalSeconds) : 0);
        }
    }

    private sealed record Measured(DateTimeOffset? Oldest, int SetAside);
}
