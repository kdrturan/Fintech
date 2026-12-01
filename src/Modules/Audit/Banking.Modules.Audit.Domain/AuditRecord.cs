namespace Banking.Modules.Audit.Domain;

/// <summary>
/// One thing that happened in the bank, as an auditor asks about it: what happened, when, who did it, whose it was, and
/// the event itself. A record is written once and never changed or removed: the class has nothing that changes it, and
/// the database refuses UPDATE, DELETE and TRUNCATE on its table (migration InitialAudit). Whoever gets past that still
/// cannot hide it: every record is linked to the one before it by a keyed hash (<see cref="AuditChain"/>).
/// </summary>
public sealed class AuditRecord
{
    private AuditRecord(
        Guid messageId,
        string eventType,
        DateTimeOffset? occurredAt,
        Guid? actorId,
        Guid? userId,
        string? subject,
        string payload)
    {
        MessageId = messageId;
        EventType = eventType;
        OccurredAt = occurredAt;
        ActorId = actorId;
        UserId = userId;
        Subject = subject;
        Payload = payload;
    }

    /// <summary>The event's message id: one record per event, however often it is delivered.</summary>
    public Guid MessageId { get; }

    /// <summary>Such as <c>ledger.cash_deposited.v1</c>.</summary>
    public string EventType { get; }

    /// <summary>When it happened in the module that published it, not when Audit heard of it. Null if the publisher did not say.</summary>
    public DateTimeOffset? OccurredAt { get; }

    /// <summary>Who did it: the teller who paid cash in, the customer who asked for a transfer. Null when the event does not say.</summary>
    public Guid? ActorId { get; }

    /// <summary>Whose account, transfer or session it was. Null for an event Audit does not know.</summary>
    public Guid? UserId { get; }

    /// <summary>What it happened to, such as <c>account:0193…</c> (<see cref="AuditSubject"/>).</summary>
    public string? Subject { get; }

    /// <summary>The event's JSON, byte for byte as it was published. The other fields are only an index into it.</summary>
    public string Payload { get; }

    /// <summary>
    /// The <see cref="Hash"/> of the record before it, or <see cref="AuditChain.Genesis"/> for the first one. Null for a
    /// record written before the chain existed (4.6).
    /// </summary>
    public byte[]? PreviousHash { get; private set; }

    /// <summary>The record's link in the chain: a keyed hash of <see cref="PreviousHash"/> and of everything above.</summary>
    public byte[]? Hash { get; private set; }

    /// <param name="messageId">The event's message id.</param>
    /// <param name="eventType">The type it was published under.</param>
    /// <param name="occurredAt">When it happened, from the message.</param>
    /// <param name="payload">The event's JSON.</param>
    /// <param name="actorId">Who did it, if the event says.</param>
    /// <param name="userId">Whose it was, if the event says.</param>
    /// <param name="subject">What it happened to, from <see cref="AuditSubject"/>.</param>
    public static AuditRecord Create(
        Guid messageId,
        string eventType,
        DateTimeOffset? occurredAt,
        string payload,
        Guid? actorId = null,
        Guid? userId = null,
        string? subject = null)
    {
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("An audit record needs the id of the message it records.", nameof(messageId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);

        // An empty id is not "nobody": it is an event that lost who it was about. Better rejected than recorded as fact.
        RejectEmpty(actorId, nameof(actorId));
        RejectEmpty(userId, nameof(userId));

        return new AuditRecord(messageId, eventType, occurredAt, actorId, userId, subject, payload);
    }

    /// <summary>Only <see cref="AuditChain.Append"/> calls this, once.</summary>
    internal void Link(byte[] previousHash, byte[] hash)
    {
        PreviousHash = previousHash;
        Hash = hash;
    }

    private static void RejectEmpty(Guid? id, string name)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("An empty id names nobody. Leave it out instead.", name);
        }
    }
}
