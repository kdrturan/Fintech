using Banking.Web.Idempotency;
using Microsoft.AspNetCore.Http;

namespace Banking.UnitTests.Web;

/// <summary>The id an idempotent request's operation gets from its key (5.10): the same three, the same id; anything else, another.</summary>
public sealed class IdempotentOperationTests
{
    private static readonly Guid Ahmet = Guid.Parse("0193a1b2-0000-7000-8000-000000000001");

    [Fact]
    public void The_same_user_key_and_operation_always_give_the_same_id()
    {
        var first = IdempotentOperation.Id(Ahmet, "key-1", "transfers.create");
        var again = IdempotentOperation.Id(Ahmet, "key-1", "transfers.create");

        again.ShouldBe(first);
    }

    [Fact]
    public void Another_user_key_or_operation_gives_another_id()
    {
        var id = IdempotentOperation.Id(Ahmet, "key-1", "transfers.create");

        IdempotentOperation.Id(Guid.Parse("0193a1b2-0000-7000-8000-000000000002"), "key-1", "transfers.create").ShouldNotBe(id);
        IdempotentOperation.Id(Ahmet, "key-2", "transfers.create").ShouldNotBe(id);
        IdempotentOperation.Id(Ahmet, "KEY-1", "transfers.create").ShouldNotBe(id);
        IdempotentOperation.Id(Ahmet, "key-1", "ledger.deposit").ShouldNotBe(id);
    }

    [Fact]
    public void The_id_is_a_version_8_uuid()
    {
        var id = IdempotentOperation.Id(Ahmet, "key-1", "transfers.create");

        id.Version.ShouldBe(8);
        (id.Variant & 0b1100).ShouldBe(0b1000);
    }

    [Fact]
    public void The_id_is_known_ahead_so_it_never_changes_between_versions()
    {
        // Ids already stored (a transfer, a deposit's key) must still be found by a retry after an upgrade: the derivation is
        // fixed. Worked out once: SHA-256 of "transfers.create\n0193a1b2-0000-7000-8000-000000000001\nkey-1".
        IdempotentOperation.Id(Ahmet, "key-1", "transfers.create").ShouldBe(Expected);
    }

    [Fact]
    public void Only_an_action_marked_idempotent_has_an_operation()
    {
        Should.Throw<InvalidOperationException>(() => IdempotentOperation.Id(new DefaultHttpContext(), "transfers.create"));
    }

    private static Guid Expected { get; } = Guid.Parse("2d180c10-67a7-8b11-8b11-2970b94b46ca");
}
