using Banking.SharedKernel;

namespace Banking.Modules.Ledger.Domain;

/// <summary>
/// Something a journal entry knows that its postings do not show, recorded by the entry itself. Internal to the
/// module: persistence turns these into integration events (Ledger.Contracts) in the same transaction as the entry.
/// What the postings do show (money in, money out) needs no record: an entry that is stored is posted.
/// </summary>
public interface IJournalEntryEvent;

/// <summary>A teller took cash at the counter and paid it into a customer's account.</summary>
public sealed record CashDepositedEvent(AccountId AccountId, Money Amount, Guid TellerId) : IJournalEntryEvent;
