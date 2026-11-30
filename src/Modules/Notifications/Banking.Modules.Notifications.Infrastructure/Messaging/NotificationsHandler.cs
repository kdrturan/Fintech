using Banking.Messaging.Inbox;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Notifications.Application.Abstractions;
using Banking.Modules.Notifications.Domain;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Banking.Modules.Transfers.Contracts;

namespace Banking.Modules.Notifications.Infrastructure.Messaging;

/// <summary>
/// Turns the events this module listens to into notifications. Everything it needs is in the event: the Ledger names
/// the owner of an account, so nobody is asked. That keeps this module free of calls to the others, ready to become a
/// service of its own (phase 6). The inbox makes sure each event is handled once.
/// </summary>
internal sealed class NotificationsHandler(NotificationsDbContext db, INotificationSender sender) : IMessageHandler<NotificationsDbContext>
{
    /// <summary>The routing keys the consumer's queue is bound to. Only these reach <see cref="HandleAsync"/>.</summary>
    public static readonly string[] Listens =
    [
        AccountCredited.EventType,
        AccountDebited.EventType,
        TransferFailed.EventType,
        SessionRevokedForReuse.EventType,
    ];

    public async Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        Notification notification;
        try
        {
            notification = Notify(message);
        }
        catch (ArgumentException exception)
        {
            // An event the domain refuses, such as one without an owner, is as broken as unreadable JSON: no retry fixes it.
            throw new UnreadableMessageException($"Message {message.Id} ({message.Type}) cannot become a notification: {exception.Message}", exception);
        }

        db.Notifications.Add(notification);

        // Before the commit, so a failed commit sends again when the message comes back: a user may get a message twice,
        // never none. A real provider will need sending after the commit, from the stored rows (see the 4.5 guide).
        await sender.SendAsync(notification, cancellationToken);
    }

    private static Notification Notify(IncomingMessage message) => message.Type switch
    {
        AccountCredited.EventType => FromCredit(message.Id, message.Read<AccountCredited>()),
        AccountDebited.EventType => FromDebit(message.Id, message.Read<AccountDebited>()),
        TransferFailed.EventType => FromFailure(message.Id, message.Read<TransferFailed>()),
        SessionRevokedForReuse.EventType => FromRevoked(message.Id, message.Read<SessionRevokedForReuse>()),

        // Only reachable if the queue is bound to more than this handler knows. Trying again would not help.
        _ => throw new UnreadableMessageException($"Notifications does not handle {message.Type}."),
    };

    private static Notification FromCredit(Guid messageId, AccountCredited credited) =>
        Notification.MoneyIn(messageId, credited.OwnerId, credited.AccountId, credited.Amount, credited.Currency);

    private static Notification FromDebit(Guid messageId, AccountDebited debited) =>
        Notification.MoneyOut(messageId, debited.OwnerId, debited.AccountId, debited.Amount, debited.Currency);

    private static Notification FromFailure(Guid messageId, TransferFailed failed) =>
        Notification.TransferFailed(messageId, failed.RequestedBy, failed.Amount, failed.Currency, failed.Reason);
    
    private static Notification FromRevoked(Guid messageId, SessionRevokedForReuse revoked) =>
        Notification.SessionRevoked(messageId, revoked.UserId);
}
