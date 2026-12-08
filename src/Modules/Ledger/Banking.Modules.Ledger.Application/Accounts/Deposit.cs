using Banking.Modules.Ledger.Application.Abstractions;
using Banking.Modules.Ledger.Domain;
using Banking.SharedKernel;
using MediatR;

namespace Banking.Modules.Ledger.Application.Accounts;

/// <summary>
/// Cash paid in for a customer, for example at a branch. It stands in for the money that later phases
/// will receive from outside the bank (EFT, card top-ups), so that transfers have something to move.
/// </summary>
/// <param name="AccountId">The customer account the cash is paid into.</param>
/// <param name="Amount">Must be positive.</param>
/// <param name="Currency">ISO 4217 code; must be the account's currency.</param>
/// <param name="TellerId">The teller paying the cash in, from the access token: the deposit records who did it.</param>
/// <param name="OperationId">
/// The deposit's idempotency key in the Ledger, worked out from the request's Idempotency-Key: a retry posts nothing new
/// even after that key is gone. The <c>operationId</c> of the entry in the account's statement.
/// </param>
public sealed record DepositCommand(Guid AccountId, decimal Amount, string Currency, Guid TellerId, Guid OperationId) : IRequest<Result<AccountResponse>>;

public sealed class DepositHandler(IAccountRepository accounts, ILedgerPoster poster) : IRequestHandler<DepositCommand, Result<AccountResponse>>
{
    public async Task<Result<AccountResponse>> Handle(DepositCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var money = Money.TryCreate(request.Amount, request.Currency);
        if (money.IsFailure)
        {
            return money.Error!;
        }

        if (!money.Value.IsPositive)
        {
            return LedgerErrors.AmountMustBePositive;
        }

        var accountId = new AccountId(request.AccountId);
        var account = await accounts.FindAsync(accountId, cancellationToken);
        if (account is null || !account.IsCustomerAccount)
        {
            return LedgerErrors.AccountNotFound(accountId);
        }

        var entry = JournalEntry.CashDeposit(request.OperationId, accountId, money.Value, request.TellerId);

        var posted = await poster.PostAsync(entry, cancellationToken);
        if (posted.IsFailure)
        {
            return posted.Error!;
        }

        var updated = await accounts.FindAsync(accountId, cancellationToken);
        return AccountResponse.From(updated!);
    }
}
