using System.Diagnostics.Metrics;

namespace Banking.Modules.Ledger.Infrastructure.Reconciliation;

/// <summary>
/// What the latest reconciliation says (faz-5-kararlar §11):
/// <list type="bullet">
/// <item><see cref="Differences"/>: how many it found. Anything above 0 is an alarm.</item>
/// <item><see cref="LastRun"/>: when it finished. The count alone looks the same on the day the job stops running.</item>
/// </list>
/// Read from the database, so every instance shows them, whichever one ran, also after a restart. Before the first run
/// there is no value at all: a 0 would say the ledger agrees when nobody has looked.
/// </summary>
public sealed class ReconciliationMetrics
{
    public const string MeterName = "Banking.Ledger";

    public const string Differences = "banking.reconciliation.differences";

    public const string LastRun = "banking.reconciliation.last_run_timestamp";

    // Written by the reconciliation loop, read by the exporter's thread.
    private volatile LatestReconciliation? _latest;

    public ReconciliationMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        var meter = meters.Create(MeterName);
        meter.CreateObservableGauge(
            Differences,
            () => _latest is { } latest ? [new Measurement<int>(latest.Differences)] : Array.Empty<Measurement<int>>(),
            unit: "{difference}",
            description: "Differences the latest ledger reconciliation found. Anything above 0 is an alarm.");

        // The moment, not the age: the receiver has a clock too, and its alarm then also grows while this process is stuck.
        meter.CreateObservableGauge(
            LastRun,
            () => _latest is { } latest ? [new Measurement<long>(latest.FinishedAt.ToUnixTimeSeconds())] : Array.Empty<Measurement<long>>(),
            unit: "s",
            description: "When the latest ledger reconciliation finished, in seconds since 1970 (UTC).");
    }

    internal void Latest(LatestReconciliation? latest) => _latest = latest;
}
