namespace Banking.SharedKernel.Cleanup;

/// <summary>How long each kind of row is kept, and how the cleanup runs. Checked when the application starts.</summary>
public sealed class CleanupOptions
{
    public const string SectionName = "Cleanup";

    public const int MaxBatchSize = 10_000;

    /// <summary>Tests switch the loop off and run a round themselves.</summary>
    public bool Enabled { get; set; } = true;

    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    public int BatchSize { get; set; } = 1000;

    /// <summary>Published outbox rows: nothing reads them once the broker has the message.</summary>
    public TimeSpan OutboxRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Handled inbox rows. Longer than a copy of a message can wait in a dead letter queue
    /// (<c>MessageConsumers:DeadLetterRetention</c>): a copy sent back from there must still be recognised.
    /// </summary>
    public TimeSpan InboxRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Completed Idempotency-Key requests: a client retries within hours, not days.</summary>
    public TimeSpan IdempotencyRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// A key whose request never finished, because its process died, is given back after this long, so a retry with it
    /// is no longer answered 409 for ever (docs/adr/0012). The retry runs the request again: a transfer or a deposit then
    /// finds what the dead request did (5.10), an account opening opens a second account (accepted in 5.7).
    /// </summary>
    public TimeSpan AbandonedIdempotencyAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Sessions that ended, by expiry or revocation, with their refresh tokens: kept a while for inquiries.</summary>
    public TimeSpan SessionRetention { get; set; } = TimeSpan.FromDays(30);
}
