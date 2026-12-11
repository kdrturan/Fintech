namespace Banking.Modules.Notifications.Infrastructure.Delivery;

/// <summary>How stored notifications are sent. Checked when the application starts.</summary>
public sealed class NotificationDeliveryOptions
{
    public const string SectionName = "NotificationDelivery";

    public const int MaxBatchSize = 1000;

    /// <summary>Tests switch the background loop off and run <see cref="NotificationDelivery"/> themselves.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long a notification may wait at most before the delivery looks again, when nothing was waiting.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Notifications per round, over one connection to the mail server. After a full batch the next round starts at once.</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>How often sending a notification may fail before it is set aside for a person.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>
    /// How long a notification waits after a failure, doubled after every further one: with five attempts, 15 minutes
    /// from the first failure to the last. Longer than the outbox's 5 seconds, because mail servers refuse for minutes:
    /// many turn an unknown sender away at first and expect it to come back (greylisting).
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(1);
}
