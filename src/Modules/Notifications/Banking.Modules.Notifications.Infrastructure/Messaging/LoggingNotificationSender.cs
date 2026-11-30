using Banking.Modules.Notifications.Application.Abstractions;
using Banking.Modules.Notifications.Domain;
using Microsoft.Extensions.Logging;

namespace Banking.Modules.Notifications.Infrastructure.Messaging;

/// <summary>
/// Stands in for an SMS or e-mail provider: it only writes a log line. The text is not logged: it carries amounts, and
/// logs are kept longer and read by more people than the notification itself.
/// </summary>
internal sealed partial class LoggingNotificationSender(ILogger<LoggingNotificationSender> logger) : INotificationSender
{
    public Task SendAsync(Notification notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);

        Sent(logger, notification.Id, notification.Kind, notification.UserId);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Notification {NotificationId} ({Kind}) sent to user {UserId}.")]
    private static partial void Sent(ILogger logger, Guid notificationId, NotificationKind kind, Guid userId);
}
