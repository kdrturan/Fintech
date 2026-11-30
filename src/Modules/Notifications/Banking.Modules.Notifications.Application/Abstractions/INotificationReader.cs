using Banking.Modules.Notifications.Domain;

namespace Banking.Modules.Notifications.Application.Abstractions;

/// <summary>Reads one user's notifications.</summary>
public interface INotificationReader
{
    /// <summary>Newest first, at most <paramref name="count"/>, and only those older than <paramref name="before"/> when it is given.</summary>
    Task<IReadOnlyList<StoredNotification>> ListAsync(Guid userId, long? before, int count, CancellationToken cancellationToken);
}

/// <summary>
/// A notification as stored. <paramref name="Position"/> is assigned by the database when the row is written, so a
/// notification stored later always gets a higher one; the list is ordered by it.
/// </summary>
public sealed record StoredNotification(long Position, Guid Id, NotificationKind Kind, string Text, DateTimeOffset CreatedAt);
