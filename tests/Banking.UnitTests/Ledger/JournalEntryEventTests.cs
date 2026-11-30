using Banking.Modules.Ledger.Domain;
using Banking.SharedKernel;

namespace Banking.UnitTests.Ledger;

/// <summary>
/// A cash deposit records who paid it in; its postings are those of any deposit. Persistence turns the record into an
/// outbox row, next to the credit that every posting on a customer account produces.
/// </summary>
public sealed class JournalEntryEventTests
{
    private static readonly AccountId Ahmet = AccountId.New();

    private static readonly Guid Teller = Guid.CreateVersion7();

    [Fact]
    public void A_cash_deposit_debits_the_bank_s_cash_and_credits_the_customer()
    {
        var amount = Money.Of(250m, Currency.TRY);

        var entry = JournalEntry.CashDeposit(Guid.CreateVersion7(), Ahmet, amount, Teller);

        entry.Postings.ShouldBe(
        [
            new Posting(BankAccounts.Cash(Currency.TRY), Direction.Debit, amount),
            new Posting(Ahmet, Direction.Credit, amount),
        ]);
    }

    [Fact]
    public void A_cash_deposit_records_the_teller_who_paid_it_in()
    {
        var amount = Money.Of(250m, Currency.USD);

        var entry = JournalEntry.CashDeposit(Guid.CreateVersion7(), Ahmet, amount, Teller);

        entry.Events.ShouldBe([new CashDepositedEvent(Ahmet, amount, Teller)]);
    }

    [Fact]
    public void A_cash_deposit_without_a_teller_is_refused()
    {
        Should.Throw<ArgumentException>(() => JournalEntry.CashDeposit(Guid.CreateVersion7(), Ahmet, Money.Of(250m, Currency.TRY), Guid.Empty));
    }

    [Fact]
    public void Any_other_entry_has_nothing_more_to_tell_than_its_postings()
    {
        var amount = Money.Of(30m, Currency.TRY);

        var entry = JournalEntry.Create(Guid.CreateVersion7(), [new(Ahmet, Direction.Debit, amount), new(AccountId.New(), Direction.Credit, amount)]);

        entry.Events.ShouldBeEmpty();
        entry.Reverse(Guid.CreateVersion7()).Events.ShouldBeEmpty();
    }

    [Fact]
    public void Clearing_forgets_what_was_recorded()
    {
        var entry = JournalEntry.CashDeposit(Guid.CreateVersion7(), Ahmet, Money.Of(250m, Currency.TRY), Teller);

        entry.ClearEvents();

        entry.Events.ShouldBeEmpty();
    }
}
