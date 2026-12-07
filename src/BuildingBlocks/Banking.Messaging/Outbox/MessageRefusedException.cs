namespace Banking.Messaging.Outbox;

/// <summary>
/// The broker was reached and answered no to this message: a nack, or the message came back unrouted. Only this counts
/// as a failed attempt of the message (<see cref="OutboxMessage.Attempts"/>). A broker that cannot be reached at all is
/// not the message's fault: every message would fail, and none should be set aside for it.
/// </summary>
public sealed class MessageRefusedException : Exception
{
    public MessageRefusedException()
    {
    }

    public MessageRefusedException(string message)
        : base(message)
    {
    }

    public MessageRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
