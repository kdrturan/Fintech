using Banking.Modules.Audit.Domain;

namespace Banking.UnitTests.Audit;

/// <summary>
/// The hash covers every field and the record before it, under a key: change any of them, or the key, and the hash is
/// another one.
/// </summary>
public sealed class AuditChainTests
{
    private static readonly byte[] Key = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

    private static readonly AuditChain Chain = new(Key);

    private static readonly Guid Message = Guid.CreateVersion7();

    private static readonly Guid Teller = Guid.CreateVersion7();

    private static readonly Guid Owner = Guid.CreateVersion7();

    private static readonly DateTimeOffset When = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private static readonly byte[] Previous = [.. Enumerable.Repeat((byte)7, AuditChain.HashSize)];

    [Fact]
    public void The_first_record_links_to_zeros()
    {
        AuditChain.Genesis.ShouldBe(new byte[32]);
    }

    [Fact]
    public void A_record_carries_the_hash_before_it_and_its_own()
    {
        var record = Deposit();

        Chain.Append(record, Previous);

        record.PreviousHash.ShouldBe(Previous);
        record.Hash.ShouldNotBeNull().Length.ShouldBe(AuditChain.HashSize);
        Chain.Check(record, Previous).ShouldBe(AuditLink.Intact);
    }

    [Fact]
    public void The_same_record_gets_the_same_hash_under_the_same_key_and_another_under_another()
    {
        var first = Deposit();
        var again = Deposit();
        var otherKey = Deposit();

        Chain.Append(first, Previous);
        Chain.Append(again, Previous);
        new AuditChain([.. Enumerable.Range(2, 32).Select(i => (byte)i)]).Append(otherKey, Previous);

        again.Hash.ShouldBe(first.Hash);
        otherKey.Hash.ShouldNotBe(first.Hash);
    }

    [Theory]
    [InlineData("message")]
    [InlineData("type")]
    [InlineData("time")]
    [InlineData("no time")]
    [InlineData("actor")]
    [InlineData("no actor")]
    [InlineData("user")]
    [InlineData("subject")]
    [InlineData("payload")]
    [InlineData("previous")]
    public void Every_field_is_in_the_hash(string change)
    {
        var original = Deposit();
        Chain.Append(original, Previous);

        var previous = change == "previous" ? AuditChain.Genesis : Previous;
        var changed = change switch
        {
            "message" => Fields.Deposit with { Message = Guid.CreateVersion7() },
            "type" => Fields.Deposit with { Type = "ledger.account_credited.v1" },
            "time" => Fields.Deposit with { OccurredAt = When.AddMilliseconds(1) },
            "no time" => Fields.Deposit with { OccurredAt = null },
            "actor" => Fields.Deposit with { Actor = Guid.CreateVersion7() },
            "no actor" => Fields.Deposit with { Actor = null },
            "user" => Fields.Deposit with { User = Guid.CreateVersion7() },
            "subject" => Fields.Deposit with { Subject = AuditSubject.Account(Guid.CreateVersion7()) },
            "payload" => Fields.Deposit with { Payload = """{"amount":2500}""" },
            _ => Fields.Deposit,
        };
        var changedRecord = changed.Create();
        Chain.Append(changedRecord, previous);

        changedRecord.Hash.ShouldNotBe(original.Hash);
    }

    [Fact]
    public void A_character_moved_from_one_field_to_the_next_changes_the_hash()
    {
        // A marker byte between the fields is not enough: the text itself may contain that byte. Without the lengths,
        // both would be written as [1] "account:1" [1] [1] "{}".
        var one = (Fields.Deposit with { Subject = "account:1", Payload = "\u0001{}" }).Create();
        var other = (Fields.Deposit with { Subject = "account:1\u0001", Payload = "{}" }).Create();
        Chain.Append(one, Previous);
        Chain.Append(other, Previous);

        one.Hash.ShouldNotBe(other.Hash);
    }

    [Fact]
    public void A_missing_value_is_not_an_empty_one()
    {
        var missing = (Fields.Deposit with { Subject = null }).Create();
        var empty = (Fields.Deposit with { Subject = string.Empty }).Create();
        Chain.Append(missing, Previous);
        Chain.Append(empty, Previous);

        missing.Hash.ShouldNotBe(empty.Hash);
    }

    [Fact]
    public void A_record_that_follows_another_record_is_a_broken_link()
    {
        var record = Deposit();
        Chain.Append(record, Previous);

        Chain.Check(record, AuditChain.Genesis).ShouldBe(AuditLink.Broken);
    }

    [Fact]
    public void A_hash_made_with_another_key_is_an_altered_record()
    {
        var record = Deposit();
        new AuditChain([.. Enumerable.Range(2, 32).Select(i => (byte)i)]).Append(record, Previous);

        Chain.Check(record, Previous).ShouldBe(AuditLink.Altered);
    }

    [Fact]
    public void A_record_never_linked_is_unsealed()
    {
        Chain.Check(Deposit(), Previous).ShouldBe(AuditLink.Unsealed);
    }

    [Fact]
    public void A_record_is_linked_once()
    {
        var record = Deposit();
        Chain.Append(record, Previous);

        Should.Throw<InvalidOperationException>(() => Chain.Append(record, AuditChain.Genesis));
        record.PreviousHash.ShouldBe(Previous);
    }

    [Fact]
    public void A_key_shorter_than_the_hash_is_refused()
    {
        Should.Throw<ArgumentException>(() => new AuditChain(new byte[31])).ParamName.ShouldBe("key");
    }

    [Fact]
    public void A_previous_hash_of_another_length_is_refused()
    {
        Should.Throw<ArgumentException>(() => Chain.Append(Deposit(), new byte[31])).ParamName.ShouldBe("previousHash");
    }

    private static AuditRecord Deposit() => Fields.Deposit.Create();

    /// <summary>A record's fields, so that a test can change one of them with <c>with</c>, null included.</summary>
    private sealed record Fields(Guid Message, string Type, DateTimeOffset? OccurredAt, Guid? Actor, Guid? User, string? Subject, string Payload)
    {
        public static Fields Deposit { get; } =
            new(AuditChainTests.Message, "ledger.cash_deposited.v1", When, Teller, Owner, "account:0193", """{"amount":250}""");

        public AuditRecord Create() => AuditRecord.Create(Message, Type, OccurredAt, Payload, Actor, User, Subject);
    }
}
