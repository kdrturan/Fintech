using System.Diagnostics.Metrics;
using Banking.Modules.Transfers.Domain;

namespace Banking.Modules.Transfers.Infrastructure;

/// <summary>
/// <list type="bullet">
/// <item><see cref="Settled"/>: transfers that reached a final status, counted once each, when that status is stored: by the
/// request, or by the recovery job after a crash. Is the share of failed transfers rising, and why?</item>
/// <item><see cref="SetAside"/>: transfers the recovery job gave up on. The customer's money may have moved or not, and
/// nothing but a person will find out.</item>
/// </list>
/// </summary>
public sealed class TransferMetrics
{
    public const string MeterName = "Banking.Transfers";

    public const string Settled = "banking.transfers";

    public const string SetAside = "banking.transfers.set_aside";

    /// <summary><c>completed</c> or <c>failed</c>.</summary>
    public const string StatusTag = "banking.transfer.status";

    /// <summary>On a failed transfer, the Ledger's stable code, such as <c>ledger.insufficient_funds</c>: a short, fixed list.</summary>
    public const string ReasonTag = "error.type";

    private const int Unknown = -1;

    private readonly Counter<long> _settled;
    private int _setAside = Unknown;

    public TransferMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        var meter = meters.Create(MeterName);
        _settled = meter.CreateCounter<long>(
            Settled,
            unit: "{transfer}",
            description: "Transfers that reached a final status.");
        meter.CreateObservableGauge(
            SetAside,
            ObserveSetAside,
            unit: "{transfer}",
            description: "Transfers that could not be finished after a crash, set aside for a person. Anything above 0 is an alarm.");
    }

    /// <summary>What the recovery job found after its round, in the database: the same number on every instance.</summary>
    internal void WaitingForAPerson(int count) => Volatile.Write(ref _setAside, count);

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

    private IEnumerable<Measurement<int>> ObserveSetAside()
    {
        // Written by the recovery job, read by the exporter's thread. No value before the first round: nobody has looked.
        var count = Volatile.Read(ref _setAside);
        if (count != Unknown)
        {
            yield return new Measurement<int>(count);
        }
    }
}
