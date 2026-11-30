using Banking.Modules.Notifications.Domain;

namespace Banking.Modules.Notifications.Application.Abstractions;

/// <summary>
/// Delivers a notification to the user's phone or inbox. Today only a stand-in that logs; a real SMS or e-mail provider
/// comes later, behind this same interface.
/// </summary>
public interface INotificationSender
{
    Task SendAsync(Notification notification, CancellationToken cancellationToken);
}
