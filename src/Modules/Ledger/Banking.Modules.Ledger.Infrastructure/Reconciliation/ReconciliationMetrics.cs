using System.Diagnostics.Metrics;

namespace Banking.Modules.Ledger.Infrastructure.Reconciliation;

/// <summary>
/// How many differences the latest reconciliation found (faz-5-kararlar §11). Anything above 0 is an alarm. Read from the
/// database, so every instance shows it, whichever one ran, also after a restart. Before the first run there is no value
/// at all: a 0 would say the ledger agrees when nobody has looked.
/// </summary>
public sealed class ReconciliationMetrics
{
    public const string MeterName = "Banking.Ledger";

    public const string Differences = "banking.reconciliation.differences";

    private const int Unknown = -1;

    private int _differences = Unknown;

    public ReconciliationMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        meters.Create(MeterName).CreateObservableGauge(
            Differences,
            Observe,
            description: "Differences the latest ledger reconciliation found. Anything above 0 is an alarm.");
    }

    internal void Latest(int? differences) => Volatile.Write(ref _differences, differences ?? Unknown);

    private IEnumerable<Measurement<int>> Observe()
    {
        // Written by the reconciliation loop, read by the exporter's thread.
        var differences = Volatile.Read(ref _differences);
        if (differences != Unknown)
        {
            yield return new Measurement<int>(differences);
        }
    }
}
