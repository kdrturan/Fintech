using Banking.Messaging.Outbox;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Identity.Domain;

namespace Banking.Modules.Identity.Infrastructure.Persistence;

/// <summary>Turns what a session recorded (Domain) into what other modules may read (Contracts).</summary>
internal static class IdentityOutbox
{
    public static IEnumerable<OutboxMessage> MessagesFor(Session session) =>
        session.Events.Select(happened => happened switch
        {
            SessionStartedEvent => OutboxMessage.Create(SignedIn.EventType, new SignedIn(session.UserId, session.Id.Value)),

            SessionRevokedForReuseEvent => OutboxMessage.Create(
                SessionRevokedForReuse.EventType,
                new SessionRevokedForReuse(session.UserId, session.Id.Value)),

            _ => throw new InvalidOperationException($"No integration event for {happened.GetType().Name}."),
        });
}
