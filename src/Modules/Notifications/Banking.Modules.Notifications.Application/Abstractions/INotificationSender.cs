using Banking.Modules.Notifications.Domain;

namespace Banking.Modules.Notifications.Application.Abstractions;

/// <summary>Sends a stored notification to the user. One implementation today: e-mail over SMTP.</summary>
public interface INotificationSender
{
    /// <summary>Returns once the server has taken the notification.</summary>
    /// <param name="notification">What to send.</param>
    /// <param name="address">The user's e-mail address.</param>
    /// <param name="cancellationToken">Cancels the sending.</param>
    /// <exception cref="DeliveryUnavailableException">Nothing can be sent at the moment, this notification or any other.</exception>
    /// <exception cref="DeliveryRefusedException">The server was reached and refused this one.</exception>
    Task SendAsync(Notification notification, string address, CancellationToken cancellationToken);
}
