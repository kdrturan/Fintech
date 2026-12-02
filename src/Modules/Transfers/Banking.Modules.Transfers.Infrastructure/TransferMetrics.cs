using System.Diagnostics.Metrics;
using Banking.Modules.Transfers.Domain;

namespace Banking.Modules.Transfers.Infrastructure;

/// <summary>
/// Transfers that reached a final status, counted once each, when that status is stored: by the request, or by the
/// recovery job after a crash. Is the share of failed transfers rising, and why?
/// </summary>
public sealed class TransferMetrics
{
    public const string MeterName = "Banking.Transfers";

    public const string Settled = "banking.transfers";

    /// <summary><c>completed</c> or <c>failed</c>.</summary>
    public const string StatusTag = "banking.transfer.status";

    /// <summary>On a failed transfer, the Ledger's stable code, such as <c>ledger.insufficient_funds</c>: a short, fixed list.</summary>
    public const string ReasonTag = "error.type";

    private readonly Counter<long> _settled;

    public TransferMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _settled = meters.Create(MeterName).CreateCounter<long>(
            Settled,
            unit: "{transfer}",
            description: "Transfers that reached a final status.");
    }

    /// <summary>Called once the final status is stored; a transfer still pending is not counted.</summary>
    internal void Stored(Transfer transfer)
    {
        switch (transfer.Status)
        {
            case TransferStatus.Completed:
                _settled.Add(1, new KeyValuePair<string, object?>(StatusTag, "completed"));
                break;
            case TransferStatus.Failed:
                _settled.Add(1, new KeyValuePair<string, object?>(StatusTag, "failed"), new KeyValuePair<string, object?>(ReasonTag, transfer.FailureReason));
                break;
            case TransferStatus.Pending:
            default:
                break;
        }
    }
}
