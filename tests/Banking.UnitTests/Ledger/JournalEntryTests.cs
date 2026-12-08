using Banking.Modules.Ledger.Domain;
using Banking.SharedKernel;

namespace Banking.UnitTests.Ledger;

public sealed class JournalEntryTests
{
    private static readonly AccountId Ahmet = AccountId.New();
    private static readonly AccountId Ayse = AccountId.New();

    [Fact]
    public void A_balanced_entry_is_created()
    {
        var entry = JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m), Credit(Ayse, 30m)]);

        entry.Postings.Count.ShouldBe(2);
        entry.Currency.ShouldBe(Currency.TRY);
    }

    [Fact]
    public void An_unbalanced_entry_is_rejected()
    {
        Should.Throw<ArgumentException>(() =>
            JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m), Credit(Ayse, 29.99m)]));
    }

    [Fact]
    public void An_entry_needs_at_least_two_postings()
    {
        Should.Throw<ArgumentException>(() => JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m)]));
    }

    [Fact]
    public void All_postings_must_share_one_currency()
    {
        Posting[] postings =
        [
            new(Ahmet, Direction.Debit, Money.Of(30m, Currency.TRY)),
            new(Ayse, Direction.Credit, Money.Of(30m, Currency.USD)),
        ];

        Should.Throw<ArgumentException>(() => JournalEntry.Create(Guid.CreateVersion7(), postings));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void Posting_amounts_must_be_positive(int amount)
    {
        Should.Throw<ArgumentException>(() =>
            JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, amount), Credit(Ayse, amount)]));
    }

    [Fact]
    public void An_entry_needs_an_idempotency_key()
    {
        Should.Throw<ArgumentException>(() => JournalEntry.Create(Guid.Empty, [Debit(Ahmet, 30m), Credit(Ayse, 30m)]));
    }

    [Fact]
    public void Changing_the_original_list_does_not_change_the_entry()
    {
        var postings = new List<Posting> { Debit(Ahmet, 30m), Credit(Ayse, 30m) };
        var entry = JournalEntry.Create(Guid.CreateVersion7(), postings);

        postings.Add(Debit(Ahmet, 1_000_000m));

        entry.Postings.Count.ShouldBe(2);
    }

    [Fact]
    public void Reverse_swaps_every_direction()
    {
        var entry = JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m), Credit(Ayse, 30m)]);

        var reversal = entry.Reverse(Guid.CreateVersion7());

        reversal.Postings.ShouldBe([Credit(Ahmet, 30m), Debit(Ayse, 30m)]);
        reversal.IdempotencyKey.ShouldNotBe(entry.IdempotencyKey);
    }

    [Fact]
    public void An_entry_moves_the_same_money_as_one_with_its_postings_in_another_order()
    {
        var entry = JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m), Credit(Ayse, 30m)]);
        var same = JournalEntry.Create(Guid.CreateVersion7(), [Credit(Ayse, 30.00m), Debit(Ahmet, 30m)]);

        entry.MovesTheSameMoneyAs(same).ShouldBeTrue();
    }

    [Fact]
    public void An_entry_does_not_move_the_same_money_as_one_with_another_amount_account_direction_or_posting()
    {
        var mehmet = AccountId.New();
        var entry = JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m), Credit(Ayse, 30m)]);

        entry.MovesTheSameMoneyAs(JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 31m), Credit(Ayse, 31m)])).ShouldBeFalse();
        entry.MovesTheSameMoneyAs(JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m), Credit(mehmet, 30m)])).ShouldBeFalse();
        entry.MovesTheSameMoneyAs(JournalEntry.Create(Guid.CreateVersion7(), [Credit(Ahmet, 30m), Debit(Ayse, 30m)])).ShouldBeFalse();
        entry.MovesTheSameMoneyAs(JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m), Credit(Ayse, 20m), Credit(mehmet, 10m)])).ShouldBeFalse();
        entry.MovesTheSameMoneyAs(JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m), Credit(Ayse, 15m), Credit(Ayse, 15m)])).ShouldBeFalse();
    }

    [Fact]
    public void An_entry_in_another_currency_does_not_move_the_same_money()
    {
        var entry = JournalEntry.Create(Guid.CreateVersion7(), [Debit(Ahmet, 30m), Credit(Ayse, 30m)]);
        var usd = JournalEntry.Create(
            Guid.CreateVersion7(),
            [new Posting(Ahmet, Direction.Debit, Money.Of(30m, Currency.USD)), new Posting(Ayse, Direction.Credit, Money.Of(30m, Currency.USD))]);

        entry.MovesTheSameMoneyAs(usd).ShouldBeFalse();
    }

    private static Posting Debit(AccountId account, decimal amount) => new(account, Direction.Debit, Money.Of(amount, Currency.TRY));

    private static Posting Credit(AccountId account, decimal amount) => new(account, Direction.Credit, Money.Of(amount, Currency.TRY));
}
