namespace Banking.Modules.Ledger.Contracts;

/// <summary>
/// Published when money comes into a customer's account, whatever brought it: a transfer, a cash deposit, later a
/// payment. One event per account, so whoever listens learns about an account without asking the Ledger who owns it.
/// The bank's own accounts are never announced. See <see cref="AccountOpened"/> for the rules of a contract.
/// </summary>
/// <param name="JournalEntryId">The entry that moved the money. Every event of one entry carries the same id.</param>
/// <param name="OperationId">
/// What the money moved for, the entry's idempotency key: for a transfer the transfer id, so this event can be matched
/// with <c>transfers.transfer_completed.v1</c>. The same id as <c>operationId</c> in <c>GET /accounts/{id}/entries</c>.
/// </param>
/// <param name="AccountId">The account the money came into.</param>
/// <param name="OwnerId">The customer it belongs to.</param>
/// <param name="Amount">Always positive.</param>
/// <param name="Currency">ISO 4217 code, such as <c>TRY</c>.</param>
public sealed record AccountCredited(
    Guid JournalEntryId,
    Guid OperationId,
    Guid AccountId,
    Guid OwnerId,
    decimal Amount,
    string Currency)
{
    public const string EventType = "ledger.account_credited.v1";
}
