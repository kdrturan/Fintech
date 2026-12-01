using System.Text.Json;
using Banking.Messaging.Inbox;
using Banking.Modules.Audit.Domain;
using Banking.Modules.Audit.Infrastructure.Chain;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Transfers.Contracts;

namespace Banking.Modules.Audit.Infrastructure.Messaging;

/// <summary>
/// Writes one audit record per event. Unlike Notifications, Audit wants every event, including ones published after it
/// was written: an event it has no mapping for is still recorded, with its type, time and JSON, only without who did it.
/// A new module's events are audited from the first one, before anyone remembers to tell Audit about them.
/// </summary>
internal sealed class AuditHandler(AuditLog log) : IMessageHandler<AuditDbContext>
{
    /// <summary>Every routing key on the exchange.</summary>
    public static readonly string[] Listens = ["#"];

    public async Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        // The payload goes into a json column. Text that is not JSON would fail there on every try; say so at once.
        RejectIfNotJson(message);

        AuditRecord record;
        try
        {
            record = Record(message);
        }
        catch (ArgumentException exception)
        {
            // An event without its owner or teller cannot be recorded as fact. No retry fixes it: a person has to look.
            throw new UnreadableMessageException($"Message {message.Id} ({message.Type}) cannot be audited: {exception.Message}", exception);
        }

        // The inbox processor's transaction is open: the record is linked and saved in it, with the inbox row.
        await log.AppendAsync(record, cancellationToken);
    }

    private static AuditRecord Record(IncomingMessage message) => message.Type switch
    {
        AccountOpened.EventType => Opened(message, message.Read<AccountOpened>()),
        AccountCredited.EventType => Credited(message, message.Read<AccountCredited>()),
        AccountDebited.EventType => Debited(message, message.Read<AccountDebited>()),
        CashDeposited.EventType => Deposited(message, message.Read<CashDeposited>()),
        TransferCompleted.EventType => Completed(message, message.Read<TransferCompleted>()),
        TransferFailed.EventType => Failed(message, message.Read<TransferFailed>()),
        UserRegistered.EventType => Registered(message, message.Read<UserRegistered>()),
        SignedIn.EventType => SessionStarted(message, message.Read<SignedIn>()),
        SignInFailed.EventType => FailedSignIn(message, message.Read<SignInFailed>()),
        SessionRevokedForReuse.EventType => Revoked(message, message.Read<SessionRevokedForReuse>()),

        // Not an error: recorded as it came, to be read by its JSON.
        _ => Create(message),
    };

    // The customer opens their own account.
    private static AuditRecord Opened(IncomingMessage message, AccountOpened opened) =>
        Create(message, actor: opened.OwnerId, user: opened.OwnerId, subject: AuditSubject.Account(opened.AccountId));

    // A posting does not say who caused it: the transfer or deposit with the same operation id does.
    private static AuditRecord Credited(IncomingMessage message, AccountCredited credited) =>
        Create(message, actor: null, user: credited.OwnerId, subject: AuditSubject.Account(credited.AccountId));

    private static AuditRecord Debited(IncomingMessage message, AccountDebited debited) =>
        Create(message, actor: null, user: debited.OwnerId, subject: AuditSubject.Account(debited.AccountId));

    // The teller paid the cash in, into the customer's account: the question phase 3 left open.
    private static AuditRecord Deposited(IncomingMessage message, CashDeposited deposited) =>
        Create(message, actor: deposited.TellerId, user: deposited.OwnerId, subject: AuditSubject.Account(deposited.AccountId));

    private static AuditRecord Completed(IncomingMessage message, TransferCompleted completed) =>
        Create(message, actor: completed.RequestedBy, user: completed.RequestedBy, subject: AuditSubject.Transfer(completed.TransferId));

    private static AuditRecord Failed(IncomingMessage message, TransferFailed failed) =>
        Create(message, actor: failed.RequestedBy, user: failed.RequestedBy, subject: AuditSubject.Transfer(failed.TransferId));

    private static AuditRecord Registered(IncomingMessage message, UserRegistered registered) =>
        Create(message, actor: registered.UserId, user: registered.UserId, subject: AuditSubject.User(registered.UserId));

    private static AuditRecord SessionStarted(IncomingMessage message, SignedIn signedIn) =>
        Create(message, actor: signedIn.UserId, user: signedIn.UserId, subject: AuditSubject.Session(signedIn.SessionId));

    // Someone typed this user's e-mail address with a wrong password: maybe the user, maybe not. Nobody is named as the actor.
    private static AuditRecord FailedSignIn(IncomingMessage message, SignInFailed failed) =>
        Create(message, actor: null, user: failed.UserId, subject: AuditSubject.User(failed.UserId));

    // Identity closed the session on its own, after a refresh token came back a second time.
    private static AuditRecord Revoked(IncomingMessage message, SessionRevokedForReuse revoked) =>
        Create(message, actor: null, user: revoked.UserId, subject: AuditSubject.Session(revoked.SessionId));

    private static AuditRecord Create(IncomingMessage message, Guid? actor = null, Guid? user = null, string? subject = null) =>
        AuditRecord.Create(message.Id, message.Type, message.OccurredAt, message.Payload, actor, user, subject);

    private static void RejectIfNotJson(IncomingMessage message)
    {
        try
        {
            JsonDocument.Parse(message.Payload).Dispose();
        }
        catch (JsonException exception)
        {
            throw new UnreadableMessageException($"Message {message.Id} ({message.Type}) is not JSON: {exception.Message}", exception);
        }
    }
}
