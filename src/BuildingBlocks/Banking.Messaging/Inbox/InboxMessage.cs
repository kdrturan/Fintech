namespace Banking.Messaging.Inbox;

/// <summary>
/// A message a consumer has handled, stored in the same transaction as the change handling it made. The broker delivers
/// at least once; a second delivery of the same message finds this row and changes nothing.
/// Written only by <see cref="InboxProcessor{TContext}"/>, with SQL; mapped so that migrations create the table.
/// </summary>
public sealed class InboxMessage
{
    private InboxMessage()
    {
    }

    /// <summary>The outbox id the message was published with (its AMQP <c>message-id</c>).</summary>
    public Guid MessageId { get; private set; }

    /// <summary>Which of the module's consumers handled it. A module with two consumers handles a message once in each.</summary>
    public string Consumer { get; private set; } = string.Empty;

    public string Type { get; private set; } = string.Empty;

    /// <summary>Set by the database: the start of the transaction that handled the message.</summary>
    public DateTimeOffset HandledAt { get; private set; }
}
