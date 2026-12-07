using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Banking.Messaging;

/// <summary>
/// What the messaging tells about itself, beyond its traces:
/// <list type="bullet">
/// <item><see cref="OldestWaitingAge"/>: how long the oldest message of each module's outbox has waited. The one number
/// that says whether events still leave: it grows when the broker is down or a relay is stuck, whatever the reason.</item>
/// <item><see cref="DeadLettered"/>: messages a consumer gave up on, which now wait in its dead letter queue for a person.</item>
/// </list>
/// Tags are module and consumer names and failure kinds, a handful of values each. Never an account, a user or a
/// message id: every distinct value is a series of its own, and those would be millions, and personal data besides.
/// </summary>
public sealed class MessagingMetrics
{
    public const string MeterName = "Banking.Messaging";

    public const string OldestWaitingAge = "banking.outbox.oldest_waiting_age";

    public const string DeadLettered = "banking.consumer.dead_lettered";

    public const string SetAside = "banking.outbox.set_aside";

    /// <summary>The module whose outbox it is, by its schema: <c>ledger</c>, <c>identity</c>, <c>transfers</c>.</summary>
    public const string ModuleTag = "banking.module";

    /// <summary>The consumer, by its name: <c>audit</c>, <c>notifications</c>.</summary>
    public const string ConsumerTag = "banking.consumer";

    /// <summary>Why, as OpenTelemetry names it: an exception type or one of the reasons below.</summary>
    public const string ReasonTag = "error.type";

    /// <summary>The message failed on every delivery the queue allows.</summary>
    public const string DeliveryLimit = "delivery_limit";

    /// <summary>The message had no id, so a second delivery could not be told from the first.</summary>
    public const string MissingMessageId = "missing_message_id";

    private readonly ConcurrentDictionary<string, DateTimeOffset?> _oldestWaiting = new();
    private readonly ConcurrentDictionary<string, int> _setAside = new();
    private readonly Counter<long> _deadLettered;
    private readonly TimeProvider _time;

    public MessagingMetrics(IMeterFactory meters, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _time = time;

        // From the factory, not new Meter(...): each host gets meters of its own, so tests running side by side do not
        // see each other's numbers.
        var meter = meters.Create(MeterName);
        _deadLettered = meter.CreateCounter<long>(
            DeadLettered,
            unit: "{message}",
            description: "Messages a consumer set aside in its dead letter queue.");
        meter.CreateObservableGauge(
            OldestWaitingAge,
            ObserveOldestWaiting,
            unit: "s",
            description: "How long the oldest unpublished message of a module's outbox has waited; 0 when none waits.");
        meter.CreateObservableGauge(
            SetAside,
            () => _setAside.Select(pair => new Measurement<int>(pair.Value, new KeyValuePair<string, object?>(ModuleTag, pair.Key))),
            unit: "{message}",
            description: "Outbox messages the broker refused too often, set aside for a person. Anything above 0 is an alarm.");
    }

    /// <summary>What a relay found after its round: when the oldest message still waiting happened, or null.</summary>
    internal void OutboxWaiting(string module, DateTimeOffset? oldest) => _oldestWaiting[module] = oldest;

    internal void OutboxSetAside(string module, int count) => _setAside[module] = count;

    internal void DeadLetteredMessage(string consumer, string reason) =>
        _deadLettered.Add(1, new KeyValuePair<string, object?>(ConsumerTag, consumer), new KeyValuePair<string, object?>(ReasonTag, reason));

    /// <summary>
    /// Read whenever metrics are collected, against the clock of that moment: a relay that stops measuring with a
    /// message waiting shows an age that keeps growing, which is the alarm.
    /// </summary>
    private IEnumerable<Measurement<double>> ObserveOldestWaiting()
    {
        var now = _time.GetUtcNow();
        foreach (var (module, oldest) in _oldestWaiting)
        {
            // occurred_at comes from the database's clock; a few milliseconds ahead of ours is not a negative age.
            var age = oldest is null ? 0 : Math.Max(0, (now - oldest.Value).TotalSeconds);
            yield return new Measurement<double>(age, new KeyValuePair<string, object?>(ModuleTag, module));
        }
    }
}
