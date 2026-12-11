using Banking.Modules.Notifications.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Banking.Modules.Notifications.Infrastructure.Persistence;

internal sealed class NotificationReader(NotificationsDbContext db) : INotificationReader
{
    public async Task<IReadOnlyList<StoredNotification>> ListAsync(Guid userId, long? before, int count, CancellationToken cancellationToken)
    {
        var notifications = db.Notifications.AsNoTracking().Where(notification => notification.UserId == userId);

        // Added only when there is a cursor, as for the Ledger's entries: one query with "IS NULL OR" can make
        // PostgreSQL start at the newest row instead of at the cursor.
        if (before is { } position)
        {
            notifications = notifications.Where(notification => EF.Property<long>(notification, NotificationConfiguration.PositionColumn) < position);
        }

        return await notifications
            .OrderByDescending(notification => EF.Property<long>(notification, NotificationConfiguration.PositionColumn))
            .Take(count)
            .Select(notification => new StoredNotification(
                EF.Property<long>(notification, NotificationConfiguration.PositionColumn),
                notification.Id,
                notification.Kind,
                notification.Text,
                EF.Property<DateTimeOffset>(notification, NotificationConfiguration.CreatedAtColumn)))
            .ToListAsync(cancellationToken);
    }
}
