namespace Banking.Modules.Ledger.Contracts;

/// <summary>
/// Published when a customer opens an account. The bank's own accounts are never announced. A contract: other modules,
/// and later other services, rely on it. Fields are never removed or given a new meaning; a breaking change is a new
/// type with a new version.
/// </summary>
/// <param name="AccountId">The account, as <c>GET /accounts/{id}</c> knows it.</param>
/// <param name="OwnerId">The customer it belongs to.</param>
/// <param name="Currency">ISO 4217 code, such as <c>TRY</c>.</param>
public sealed record AccountOpened(Guid AccountId, Guid OwnerId, string Currency)
{
    public const string EventType = "ledger.account_opened.v1";
}
