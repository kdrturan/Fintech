using Banking.Messaging.Outbox;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Domain;

namespace Banking.Modules.Ledger.Infrastructure.Persistence;

/// <summary>
/// Turns what a save is about to store (Domain) into what other modules may read (Contracts). Only customer accounts
/// are announced: the bank's own accounts are never shown outside the Ledger, and nobody is told about them.
/// </summary>
internal static class LedgerOutbox
{
    public static IEnumerable<OutboxMessage> MessagesFor(Account opened) =>
        opened.IsCustomerAccount
            ? [OutboxMessage.Create(AccountOpened.EventType, new AccountOpened(opened.Id.Value, opened.OwnerId!.Value, opened.Currency.Code))]
            : [];

    /// <param name="posted">An entry being stored: entries are never changed, so storing one is posting it.</param>
    /// <param name="accounts">The accounts the entry touches. The poster has them, locked; the owners come from here.</param>
    public static IEnumerable<OutboxMessage> MessagesFor(JournalEntry posted, IReadOnlyDictionary<AccountId, Account> accounts)
    {
        // A customer account is a liability: a credit is money in, a debit money out. The bank's own accounts are skipped.
        foreach (var posting in posted.Postings)
        {
            var account = Find(accounts, posting.AccountId);
            if (!account.IsCustomerAccount)
            {
                continue;
            }

            yield return posting.Direction == Direction.Credit
                ? OutboxMessage.Create(
                    AccountCredited.EventType,
                    new AccountCredited(posted.Id.Value, posted.IdempotencyKey, account.Id.Value, account.OwnerId!.Value, posting.Amount.Amount, posting.Amount.Currency.Code))
                : OutboxMessage.Create(
                    AccountDebited.EventType,
                    new AccountDebited(posted.Id.Value, posted.IdempotencyKey, account.Id.Value, account.OwnerId!.Value, posting.Amount.Amount, posting.Amount.Currency.Code));
        }

        foreach (var happened in posted.Events)
        {
            yield return happened switch
            {
                CashDepositedEvent deposited => OutboxMessage.Create(
                    CashDeposited.EventType,
                    new CashDeposited(
                        posted.Id.Value,
                        posted.IdempotencyKey,
                        deposited.AccountId.Value,
                        Find(accounts, deposited.AccountId).OwnerId!.Value,
                        deposited.Amount.Amount,
                        deposited.Amount.Currency.Code,
                        deposited.TellerId)),

                _ => throw new InvalidOperationException($"No integration event for {happened.GetType().Name}."),
            };
        }
    }

    private static Account Find(IReadOnlyDictionary<AccountId, Account> accounts, AccountId id) =>
        accounts.TryGetValue(id, out var account)
            ? account
            : throw new InvalidOperationException($"Account {id} was posted to without being loaded; its owner is unknown.");
}
