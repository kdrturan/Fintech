using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Transfers.Application.Abstractions;
using Banking.Modules.Transfers.Domain;
using Banking.SharedKernel;
using MediatR;

namespace Banking.Modules.Transfers.Application;

/// <summary>
/// Moves money between two customer accounts, synchronously: the response carries the final status.
/// A request that fails the transfer's own rules creates nothing; a transfer the Ledger rejects is kept as Failed.
/// </summary>
/// <param name="TransferId">
/// Worked out from the request's Idempotency-Key. A retry whose key is gone (given back by the cleanup, or forgotten a day
/// after it finished) asks for the same transfer, and gets it instead of a second one.
/// </param>
/// <param name="RequestedBy">The user asking, from the access token.</param>
/// <param name="SourceAccountId">Must belong to <paramref name="RequestedBy"/>; the Ledger checks.</param>
/// <param name="DestinationAccountId">Any customer account.</param>
/// <param name="Amount">Must be positive.</param>
/// <param name="Currency">ISO 4217 code; must be both accounts' currency.</param>
public sealed record CreateTransferCommand(
    Guid TransferId,
    Guid RequestedBy,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    decimal Amount,
    string Currency)
    : IRequest<Result<TransferResponse>>;

public sealed class CreateTransferHandler(ITransferRepository transfers, ILedgerApi ledger)
    : IRequestHandler<CreateTransferCommand, Result<TransferResponse>>
{
    public async Task<Result<TransferResponse>> Handle(CreateTransferCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var amount = Money.TryCreate(request.Amount, request.Currency);
        if (amount.IsFailure)
        {
            return amount.Error!;
        }

        var id = new TransferId(request.TransferId);
        var existing = await transfers.FindAsync(id, cancellationToken);
        if (existing is not null)
        {
            if (!existing.IsRequestedAs(request.RequestedBy, request.SourceAccountId, request.DestinationAccountId, amount.Value))
            {
                return IdempotencyKeyErrors.Reused;
            }

            // A retry of a transfer whose request died before it could answer: finish it as that request would have. The
            // Ledger posts it once whoever asks, and should the recovery job finish it at the same time, its outcome stands.
            return existing.Status == TransferStatus.Pending
                ? await SettleAsync(existing, cancellationToken)
                : TransferResponse.From(existing);
        }

        var created = Transfer.Create(id, request.RequestedBy, request.SourceAccountId, request.DestinationAccountId, amount.Value);
        if (created.IsFailure)
        {
            return created.Error!;
        }

        // 1. Record the intent first. If the process dies after this line, the recovery job finishes the transfer. Should
        // another request with the same id get here first, the primary key refuses this one: the money still moves once.
        var transfer = created.Value;
        await transfers.AddAsync(transfer, cancellationToken);

        return await SettleAsync(transfer, cancellationToken);
    }

    private async Task<TransferResponse> SettleAsync(Transfer transfer, CancellationToken cancellationToken)
    {
        // 2. Move the money. Its own transaction, in the Ledger.
        var posted = await TransferSettlement.PostAsync(ledger, transfer, cancellationToken);

        // 3. Record the outcome. A conflict means the recovery job got there first; its outcome stands.
        TransferSettlement.Record(transfer, posted);
        if (!await transfers.TrySaveAsync(transfer, cancellationToken))
        {
            transfer = await transfers.FindAsync(transfer.Id, cancellationToken)
                ?? throw new InvalidOperationException($"Transfer {transfer.Id} disappeared.");
        }

        return TransferResponse.From(transfer);
    }
}
