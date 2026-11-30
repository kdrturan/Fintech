namespace Banking.Modules.Ledger.Contracts;

/// <summary>
/// Published when money leaves a customer's account. The counterpart of <see cref="AccountCredited"/>, with the same
/// fields and the same rules.
/// </summary>
/// <param name="JournalEntryId">The entry that moved the money.</param>
/// <param name="OperationId">What the money moved for, the entry's idempotency key: for a transfer the transfer id.</param>
/// <param name="AccountId">The account the money left.</param>
/// <param name="OwnerId">The customer it belongs to.</param>
/// <param name="Amount">Always positive.</param>
/// <param name="Currency">ISO 4217 code, such as <c>TRY</c>.</param>
public sealed record AccountDebited(
    Guid JournalEntryId,
    Guid OperationId,
    Guid AccountId,
    Guid OwnerId,
    decimal Amount,
    string Currency)
{
    public const string EventType = "ledger.account_debited.v1";
}
