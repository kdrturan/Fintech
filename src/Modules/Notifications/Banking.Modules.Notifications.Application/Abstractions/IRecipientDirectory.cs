namespace Banking.Modules.Notifications.Application.Abstractions;

/// <summary>
/// Where a user's e-mail address comes from. This module stores none: addresses are Identity's, and events carry none
/// either, because the audit log keeps every event for good.
/// </summary>
public interface IRecipientDirectory
{
    /// <exception cref="DeliveryUnavailableException">Addresses cannot be looked up at the moment.</exception>
    Task<string> EmailOfAsync(Guid userId, CancellationToken cancellationToken);
}
