namespace Banking.Modules.Notifications.Application.Abstractions;

/// <summary>
/// Nothing can be sent at the moment: the server is down, or refuses the bank rather than one notification. No
/// notification is at fault, so no attempt is counted; the round stops and everything waits.
/// </summary>
public sealed class DeliveryUnavailableException : Exception
{
    public DeliveryUnavailableException()
    {
    }

    public DeliveryUnavailableException(string message)
        : base(message)
    {
    }

    public DeliveryUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The server was reached and refused this notification. The message is a short code, such as
/// <c>RecipientNotAccepted 550</c>, and there is no inner exception: a server's answer often repeats the address it
/// refused, and this ends up in the database and the logs (KVKK).
/// </summary>
public sealed class DeliveryRefusedException : Exception
{
    public DeliveryRefusedException()
    {
    }

    public DeliveryRefusedException(string message)
        : base(message)
    {
    }

    public DeliveryRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
