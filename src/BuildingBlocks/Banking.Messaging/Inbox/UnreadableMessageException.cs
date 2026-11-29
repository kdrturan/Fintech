namespace Banking.Messaging.Inbox;

/// <summary>
/// The message can never be handled, however often it is delivered: its payload is not the contract its type names.
/// The consumer sends it to the dead letter queue without trying again.
/// </summary>
public sealed class UnreadableMessageException : Exception
{
    public UnreadableMessageException()
    {
    }

    public UnreadableMessageException(string message)
        : base(message)
    {
    }

    public UnreadableMessageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
