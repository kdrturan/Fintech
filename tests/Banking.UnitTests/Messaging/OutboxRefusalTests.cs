using Banking.Messaging.Outbox;

namespace Banking.UnitTests.Messaging;

/// <summary>How an outbox message counts the broker's refusals (5.8): longer waits each time, set aside after the last.</summary>
public sealed class OutboxRefusalTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(5);

    private sealed record Happened(int Number);

    [Fact]
    public void Every_refusal_doubles_the_wait_before_the_next_attempt()
    {
        var message = OutboxMessage.Create("tests.happened.v1", new Happened(1));

        message.Refused("no", Now, maxAttempts: 5, Delay).ShouldBeFalse();
        message.NextAttemptAt.ShouldBe(Now + TimeSpan.FromSeconds(5));
        message.Refused("no", Now, maxAttempts: 5, Delay).ShouldBeFalse();
        message.NextAttemptAt.ShouldBe(Now + TimeSpan.FromSeconds(10));
        message.Refused("no", Now, maxAttempts: 5, Delay).ShouldBeFalse();
        message.NextAttemptAt.ShouldBe(Now + TimeSpan.FromSeconds(20));
        message.Attempts.ShouldBe(3);
        message.FailedAt.ShouldBeNull();
    }

    [Fact]
    public void The_last_allowed_refusal_sets_the_message_aside_once()
    {
        var message = OutboxMessage.Create("tests.happened.v1", new Happened(1));

        message.Refused("no", Now, maxAttempts: 2, Delay).ShouldBeFalse();
        message.Refused("no", Now, maxAttempts: 2, Delay).ShouldBeTrue();
        message.FailedAt.ShouldBe(Now);

        // Already set aside: not set aside a second time, and the first time stands.
        message.Refused("no", Now.AddHours(1), maxAttempts: 2, Delay).ShouldBeFalse();
        message.FailedAt.ShouldBe(Now);
    }

    [Fact]
    public void A_long_error_is_cut_to_what_the_column_holds()
    {
        var message = OutboxMessage.Create("tests.happened.v1", new Happened(1));

        message.Refused(new string('x', OutboxMessage.MaxErrorLength + 50), Now, maxAttempts: 5, Delay);

        message.LastError.ShouldNotBeNull().Length.ShouldBe(OutboxMessage.MaxErrorLength);
    }
}
