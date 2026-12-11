using Banking.Modules.Notifications.Application.Abstractions;
using Banking.Modules.Notifications.Domain;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Notifications.Infrastructure.Delivery;

/// <summary>
/// Sends the stored notifications that still wait, oldest first. The same idea as the outbox: an e-mail cannot take part
/// in a database transaction, so the row is stored first and sent afterwards. A crash after the server took the e-mail
/// and before the row is marked sends it again: at least once, never not at all.
/// </summary>
/// <remarks>
/// Each notification is taken, sent and marked in a transaction of its own, so a crash repeats one e-mail, not a batch.
/// One that fails waits, longer each time, while the others go on; after
/// <see cref="NotificationDeliveryOptions.MaxAttempts"/> it is set aside for a person. While nothing can be sent at all,
/// nothing is counted (<see cref="DeliveryUnavailableException"/>).
/// </remarks>
public sealed partial class NotificationDelivery(
    NotificationsDbContext db,
    IRecipientDirectory recipients,
    INotificationSender sender,
    NotificationMetrics metrics,
    IOptions<NotificationDeliveryOptions> options,
    TimeProvider time,
    ILogger<NotificationDelivery> logger)
{
    /// <returns>How many notifications were taken in this round, sent or not; a full batch means more may wait.</returns>
    /// <exception cref="DeliveryUnavailableException">Nothing can be sent at the moment. What was sent before stays marked.</exception>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var taken = 0;
        while (taken < options.Value.BatchSize && await DeliverNextAsync(cancellationToken))
        {
            taken++;
        }

        return taken;
    }

    /// <summary>When the oldest notification still waiting was stored; null if none waits.</summary>
    public Task<DateTimeOffset?> OldestWaitingAsync(CancellationToken cancellationToken) =>
        db.Notifications
            .Where(notification => notification.DeliveredAt == null && notification.DeliverySetAsideAt == null)
            .OrderBy(notification => EF.Property<long>(notification, NotificationConfiguration.PositionColumn))
            .Select(notification => (DateTimeOffset?)EF.Property<DateTimeOffset>(notification, NotificationConfiguration.CreatedAtColumn))
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>How many notifications are set aside, waiting for a person.</summary>
    public Task<int> SetAsideAsync(CancellationToken cancellationToken) =>
        db.Notifications.CountAsync(notification => notification.DeliverySetAsideAt != null, cancellationToken);

    /// <returns>False if nothing waits that is due and not taken by another instance.</returns>
    private async Task<bool> DeliverNextAsync(CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // FOR UPDATE: the row stays ours until we have marked it.
        // SKIP LOCKED: another instance of the application takes the next one instead of waiting, or sending ours too.
        var due = await db.Notifications
            .FromSql($"""
                SELECT * FROM notifications.notifications
                WHERE delivered_at IS NULL AND delivery_set_aside_at IS NULL
                  AND (next_delivery_at IS NULL OR next_delivery_at <= {time.GetUtcNow()})
                ORDER BY position
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);
        if (due is not [var notification])
        {
            return false;
        }

        string? error = null;
        try
        {
            var address = await recipients.EmailOfAsync(notification.UserId, cancellationToken);
            await sender.SendAsync(notification, address, cancellationToken);
        }
        catch (Exception exception) when (exception is not DeliveryUnavailableException && !cancellationToken.IsCancellationRequested)
        {
            // Whatever else goes wrong is counted against this notification, known or not: an error nobody thought of,
            // left uncounted, would come first in every round and hold up everyone behind it.
            // Type only: an unexpected error's text may carry the address.
            error = exception is DeliveryRefusedException ? exception.Message : exception.GetType().Name;
        }

        var setAside = false;
        if (error is null)
        {
            notification.MarkDelivered(time.GetUtcNow());
        }
        else
        {
            setAside = notification.DeliveryFailed(error, time.GetUtcNow(), options.Value.MaxAttempts, options.Value.RetryDelay);
        }

        // Not cancelled by a shutdown: the e-mail is out, and leaving now without marking the row would send it again.
        await db.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);

        Report(notification, error, setAside);
        return true;
    }

    private void Report(Notification notification, string? error, bool setAside)
    {
        if (error is null)
        {
            metrics.Delivered();
            LogDelivered(notification.Id, notification.Kind);
            return;
        }

        metrics.Failed(error);
        if (setAside)
        {
            LogSetAside(notification.Id, notification.Kind, notification.DeliveryAttempts, error);
        }
        else
        {
            LogFailed(notification.Id, notification.Kind, error, notification.NextDeliveryAt);
        }
    }

    // Never the text or the address: the text carries amounts, and logs are read by more people than the e-mail.
    [LoggerMessage(Level = LogLevel.Information, Message = "Notification {NotificationId} ({Kind}) sent.")]
    private partial void LogDelivered(Guid notificationId, NotificationKind kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sending notification {NotificationId} ({Kind}) failed: {Error}. It is tried again at {NextDeliveryAt}.")]
    private partial void LogFailed(Guid notificationId, NotificationKind kind, string error, DateTimeOffset? nextDeliveryAt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sending notification {NotificationId} ({Kind}) failed {Attempts} times, the last time with {Error}; it is set aside for a person.")]
    private partial void LogSetAside(Guid notificationId, NotificationKind kind, int attempts, string error);
}
