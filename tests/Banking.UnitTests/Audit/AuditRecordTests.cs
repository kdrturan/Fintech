using Banking.Modules.Audit.Domain;

namespace Banking.UnitTests.Audit;

/// <summary>An audit record states facts: it refuses to say "nobody" with an empty id, but may say "not known".</summary>
public sealed class AuditRecordTests
{
    private static readonly Guid Message = Guid.CreateVersion7();

    private static readonly DateTimeOffset When = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_record_keeps_what_happened_who_did_it_and_whose_it_was()
    {
        var teller = Guid.CreateVersion7();
        var owner = Guid.CreateVersion7();
        var account = Guid.CreateVersion7();

        var record = AuditRecord.Create(Message, "ledger.cash_deposited.v1", When, """{"amount":250}""", teller, owner, AuditSubject.Account(account));

        record.MessageId.ShouldBe(Message);
        record.EventType.ShouldBe("ledger.cash_deposited.v1");
        record.OccurredAt.ShouldBe(When);
        record.ActorId.ShouldBe(teller);
        record.UserId.ShouldBe(owner);
        record.Subject.ShouldBe($"account:{account}");
        record.Payload.ShouldBe("""{"amount":250}""");
    }

    [Fact]
    public void Who_and_whose_may_be_unknown()
    {
        var record = AuditRecord.Create(Message, "loyalty.points_earned.v1", occurredAt: null, """{"points":5}""");

        record.ActorId.ShouldBeNull();
        record.UserId.ShouldBeNull();
        record.Subject.ShouldBeNull();
        record.OccurredAt.ShouldBeNull();
    }

    [Fact]
    public void An_empty_actor_or_user_is_refused_instead_of_recorded_as_nobody()
    {
        Should.Throw<ArgumentException>(() => AuditRecord.Create(Message, "ledger.cash_deposited.v1", When, "{}", actorId: Guid.Empty))
            .ParamName.ShouldBe("actorId");
        Should.Throw<ArgumentException>(() => AuditRecord.Create(Message, "ledger.cash_deposited.v1", When, "{}", userId: Guid.Empty))
            .ParamName.ShouldBe("userId");
    }

    [Fact]
    public void A_record_without_its_message_is_refused()
    {
        Should.Throw<ArgumentException>(() => AuditRecord.Create(Guid.Empty, "ledger.cash_deposited.v1", When, "{}"));
    }

    [Theory]
    [InlineData("", "{}")]
    [InlineData(" ", "{}")]
    [InlineData("ledger.cash_deposited.v1", "")]
    public void A_record_needs_a_type_and_a_payload(string type, string payload)
    {
        Should.Throw<ArgumentException>(() => AuditRecord.Create(Message, type, When, payload));
    }

    [Fact]
    public void A_subject_is_its_kind_and_its_id()
    {
        var id = new Guid("01937a2c-0000-7000-8000-00000000a1b2");

        AuditSubject.Account(id).ShouldBe("account:01937a2c-0000-7000-8000-00000000a1b2");
        AuditSubject.Transfer(id).ShouldBe("transfer:01937a2c-0000-7000-8000-00000000a1b2");
        AuditSubject.Session(id).ShouldBe("session:01937a2c-0000-7000-8000-00000000a1b2");
        AuditSubject.User(id).ShouldBe("user:01937a2c-0000-7000-8000-00000000a1b2");
    }

    [Fact]
    public void A_subject_with_an_empty_id_is_refused()
    {
        Should.Throw<ArgumentException>(() => AuditSubject.Account(Guid.Empty));
    }
}
