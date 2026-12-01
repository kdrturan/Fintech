using Banking.Modules.Identity.Domain;

namespace Banking.UnitTests.Identity;

/// <summary>A session records that it started and, once, that it was revoked for reuse. Persistence turns the records into outbox rows.</summary>
public sealed class SessionEventTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset Expiry = Now.AddDays(14);

    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    [Fact]
    public void A_new_session_records_that_it_started()
    {
        var session = Session.Start(Guid.CreateVersion7(), Now);

        session.Events.ShouldBe([new SessionStartedEvent()]);
    }

    [Fact]
    public void Redeeming_a_fresh_token_records_nothing()
    {
        var (session, token) = StartedSession();

        session.Redeem(token, Now, SessionLifetime);

        session.Events.ShouldBeEmpty();
    }

    [Fact]
    public void Reusing_a_token_records_that_the_session_was_revoked()
    {
        var (session, token) = StartedSession();
        session.Redeem(token, Now, SessionLifetime);

        session.Redeem(token, Now.AddMinutes(1), SessionLifetime);

        session.Events.ShouldBe([new SessionRevokedForReuseEvent()]);
    }

    [Fact]
    public void A_revoked_session_records_it_only_once()
    {
        var (session, token) = StartedSession();
        session.Redeem(token, Now, SessionLifetime);
        session.Redeem(token, Now.AddMinutes(1), SessionLifetime);
        session.ClearEvents();

        // The thief, or the customer, tries again: the session is already revoked and has nothing new to say.
        session.Redeem(token, Now.AddMinutes(2), SessionLifetime);

        session.Events.ShouldBeEmpty();
    }

    [Fact]
    public void An_expired_token_is_not_reuse_and_records_nothing()
    {
        var (session, token) = StartedSession();

        session.Redeem(token, Expiry.AddSeconds(1), SessionLifetime);

        session.Events.ShouldBeEmpty();
    }

    [Fact]
    public void Ending_a_session_is_not_reuse_and_records_nothing()
    {
        var (session, _) = StartedSession();

        session.Revoke(Now);

        session.Events.ShouldBeEmpty();
    }

    /// <summary>A started session whose start was already handed over, as it is once saved.</summary>
    private static (Session Session, RefreshToken Token) StartedSession()
    {
        var session = Session.Start(Guid.CreateVersion7(), Now);
        session.ClearEvents();
        return (session, RefreshToken.Issue(session, "hash-1", Expiry));
    }
}
