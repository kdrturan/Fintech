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

    /// <summary>
    /// How often the broker may refuse a message before it is set aside (faz-5-kararlar §10). One attempt per round:
    /// a round stops at the first refusal, so the message is tried again on the next one.
    /// </summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>
    /// How long a refused message waits before its next attempt, doubled after every refusal: with five attempts, about
    /// a minute and a quarter from the first refusal to the message set aside.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);
}
