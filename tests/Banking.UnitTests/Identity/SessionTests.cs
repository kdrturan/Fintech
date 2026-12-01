using Banking.Modules.Identity.Domain;

namespace Banking.UnitTests.Identity;

public sealed class SessionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset Expiry = Now.AddDays(14);

    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    [Fact]
    public void A_fresh_token_is_redeemed_once_and_marked_used()
    {
        var (session, token) = NewSession();

        session.Redeem(token, Now, SessionLifetime).IsSuccess.ShouldBeTrue();

        token.UsedAt.ShouldBe(Now);
        session.RevokedAt.ShouldBeNull();
    }

    [Fact]
    public void Redeeming_a_used_token_fails_and_revokes_the_session()
    {
        var (session, token) = NewSession();
        session.Redeem(token, Now, SessionLifetime);

        var reuse = session.Redeem(token, Now.AddMinutes(1), SessionLifetime);

        reuse.Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        session.RevokedAt.ShouldBe(Now.AddMinutes(1));
    }

    [Fact]
    public void After_a_reuse_the_newest_token_is_dead_too()
    {
        var (session, stolen) = NewSession();
        session.Redeem(stolen, Now, SessionLifetime);
        var newest = RefreshToken.Issue(session, "hash-2", Expiry);
        session.Redeem(stolen, Now, SessionLifetime);

        session.Redeem(newest, Now, SessionLifetime).Error.ShouldBe(IdentityErrors.InvalidRefreshToken);
        newest.UsedAt.ShouldBeNull();
    }

    [Fact]
    public void A_used_token_that_has_also_expired_still_counts_as_reuse()
    {
        var (session, token) = NewSession();
        session.Redeem(token, Now, SessionLifetime);

        session.Redeem(token, Expiry.AddDays(1), SessionLifetime);

        session.RevokedAt.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void A_token_works_until_the_moment_it_expires(int secondsAfterExpiry, bool works)
    {
        var (session, token) = NewSession();

        session.Redeem(token, Expiry.AddSeconds(secondsAfterExpiry), SessionLifetime).IsSuccess.ShouldBe(works);

        // Waiting too long is not theft.
        session.RevokedAt.ShouldBeNull();
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    public void A_session_ends_its_lifetime_after_the_sign_in_however_fresh_its_token(int secondsAfterEnd, bool works)
    {
        var session = Session.Start(Guid.CreateVersion7(), Now);
        var end = session.EndsAt(SessionLifetime);

        // Issued a day before the end and valid for 14 more days: the session's end still wins.
        var fresh = RefreshToken.Issue(session, "hash-fresh", end.AddDays(13));

        session.Redeem(fresh, end.AddSeconds(secondsAfterEnd), SessionLifetime).IsSuccess.ShouldBe(works);
        session.RevokedAt.ShouldBeNull();
    }

    [Fact]
    public void A_session_ends_counting_from_the_sign_in()
    {
        Session.Start(Guid.CreateVersion7(), Now).EndsAt(SessionLifetime).ShouldBe(Now.AddDays(30));
    }

    [Fact]
    public void Revoking_twice_keeps_the_first_time()
    {
        var (session, _) = NewSession();

        session.Revoke(Now);
        session.Revoke(Now.AddHours(1));

        session.RevokedAt.ShouldBe(Now);
    }

    [Fact]
    public void A_token_of_another_session_is_a_bug()
    {
        var (session, _) = NewSession();
        var (_, foreign) = NewSession();

        Should.Throw<InvalidOperationException>(() => session.Redeem(foreign, Now, SessionLifetime));
    }

    private static (Session Session, RefreshToken Token) NewSession()
    {
        var session = Session.Start(Guid.CreateVersion7(), Now);
        return (session, RefreshToken.Issue(session, "hash-1", Expiry));
    }
}
