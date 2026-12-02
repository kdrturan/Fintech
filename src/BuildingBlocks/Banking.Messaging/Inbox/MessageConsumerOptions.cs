namespace Banking.Messaging.Inbox;

/// <summary>Shared by every module's consumer. Checked when the application starts.</summary>
public sealed class MessageConsumerOptions
{
    public const string SectionName = "MessageConsumers";

    public const int MaxPrefetch = 1000;

    /// <summary>Tests switch the subscriptions off and take messages one at a time themselves.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How many messages the broker hands a consumer before the consumer has acknowledged any of them.</summary>
    public int Prefetch { get; set; } = 10;

    /// <summary>
    /// How long a consumer waits before handing back a message that failed, doubled on every further failure. The
    /// consumer handles one message at a time, so the wait also slows it down while something is broken.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a consumer waits before subscribing again after its channel or connection was lost.</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a message waits in a dead letter queue for a person before the broker drops it (faz-5-kararlar §8).
    /// Part of the queue's declaration: changing it for an existing queue needs the queue deleted first, or a policy.
    /// </summary>
    public TimeSpan DeadLetterRetention { get; set; } = TimeSpan.FromDays(14);
}
