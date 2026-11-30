namespace Banking.Modules.Ledger.Contracts;

/// <summary>
/// Published when a teller pays cash into a customer's account, together with the <see cref="AccountCredited"/> of the
/// same entry. It says what the credit does not: who paid the money in. See <see cref="AccountOpened"/> for the rules
/// of a contract.
/// </summary>
/// <param name="JournalEntryId">The entry that moved the money, the same as in the <see cref="AccountCredited"/>.</param>
/// <param name="OperationId">The entry's idempotency key.</param>
/// <param name="AccountId">The account the cash was paid into.</param>
/// <param name="OwnerId">The customer it belongs to.</param>
/// <param name="Amount">Always positive.</param>
/// <param name="Currency">ISO 4217 code, such as <c>TRY</c>.</param>
/// <param name="TellerId">The teller who took the cash and paid it in.</param>
public sealed record CashDeposited(
    Guid JournalEntryId,
    Guid OperationId,
    Guid AccountId,
    Guid OwnerId,
    decimal Amount,
    string Currency,
    Guid TellerId)
{
    public const string EventType = "ledger.cash_deposited.v1";
}
