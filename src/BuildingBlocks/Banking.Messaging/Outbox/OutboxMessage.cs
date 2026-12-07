using System.Text.Json;

namespace Banking.Messaging.Outbox;

/// <summary>
/// An integration event waiting to leave its module. It is written in the same transaction as the change it reports,
/// so either both are stored or neither is: an event can be late, but never lost and never invented.
/// The relay (<see cref="OutboxRelay{TContext}"/>) publishes it later and sets <see cref="PublishedAt"/>.
/// </summary>
public sealed class OutboxMessage
{
    public const int MaxErrorLength = 1000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private OutboxMessage(Guid id, string type, string payload)
    {
        Id = id;
        Type = type;
        Payload = payload;
    }

    /// <summary>The message id. Consumers remember it to recognise a message they have already handled.</summary>
    public Guid Id { get; }

    /// <summary>What happened, with its version, such as <c>transfers.transfer_completed.v1</c>. Consumers route on it.</summary>
    public string Type { get; }

    /// <summary>The event as JSON.</summary>
    public string Payload { get; }

    /// <summary>Set by the database: the start of the transaction that stored the change.</summary>
    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>Null until the broker has confirmed the message.</summary>
    public DateTimeOffset? PublishedAt { get; private set; }

    /// <summary>
    /// The trace the change was made in, as a W3C <c>traceparent</c>, such as the request's; null when it was made
    /// outside any trace. The relay continues this trace when it publishes (<see cref="MessagingTelemetry"/>).
    /// </summary>
    public string? TraceParent { get; private set; }

    /// <summary>How often the broker refused this message (<see cref="MessageRefusedException"/>).</summary>
    public int Attempts { get; private set; }

    /// <summary>Why the broker refused it the last time.</summary>
    public string? LastError { get; private set; }

    /// <summary>After a refusal, the relay leaves the message alone until then, longer after every refusal.</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    /// <summary>
    /// Set once the broker has refused it too often: the relay passes it by from then on, so the messages behind it go
    /// out, and a person looks at it (Banking.Ops can give it back to the relay).
    /// </summary>
    public DateTimeOffset? FailedAt { get; private set; }

    /// <param name="type">The event's stable name. Never the CLR type name: that changes when code is renamed.</param>
    /// <param name="payload">The event, a contract of primitives only.</param>
    public static OutboxMessage Create<TEvent>(string type, TEvent payload)
        where TEvent : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);

        // Version 7: ids grow with time, so the relay can take the oldest first by id alone.
        return new OutboxMessage(Guid.CreateVersion7(), type, JsonSerializer.Serialize(payload, JsonOptions))
        {
            // Created while the change is being saved, so this is the trace of the code that made the change.
            TraceParent = MessagingTelemetry.CurrentTraceParent(),
        };
    }

    /// <summary>The broker has confirmed the message. Only the relay calls this; the first time stands.</summary>
    public void MarkPublished(DateTimeOffset at) => PublishedAt ??= at;

    /// <summary>
    /// The broker refused it once more. The next attempt waits <paramref name="retryDelay"/>, doubled after every further
    /// refusal: a refusal can pass by itself (a quorum queue without a leader while a node restarts refuses everything
    /// for a while), and five tries a second apart would set the message aside before it had. Returns true if this was
    /// the last attempt allowed and the message is now set aside.
    /// </summary>
    public bool Refused(string error, DateTimeOffset at, int maxAttempts, TimeSpan retryDelay)
    {
        ArgumentNullException.ThrowIfNull(error);
        Attempts++;
        LastError = error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
        NextAttemptAt = at + retryDelay * Math.Pow(2, Attempts - 1);
        if (Attempts < maxAttempts || FailedAt is not null)
        {
            return false;
        }

        FailedAt = at;
        return true;
    }
}
