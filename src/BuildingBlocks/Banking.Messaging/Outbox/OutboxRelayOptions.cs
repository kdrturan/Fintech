namespace Banking.Messaging.Outbox;

/// <summary>Shared by every module's relay. Checked when the application starts.</summary>
public sealed class OutboxRelayOptions
{
    public const string SectionName = "OutboxRelay";

    public const int MaxBatchSize = 1000;

    /// <summary>Tests switch the background loop off and run <see cref="OutboxRelay{TContext}"/> themselves.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long a message may wait at most before the relay looks again, when the outbox was empty.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Messages per round, all published while their rows are locked. A full batch means more are waiting, and the
    /// relay starts the next round at once instead of waiting for <see cref="Interval"/>.
    /// </summary>
    public int BatchSize { get; set; } = 100;
}
