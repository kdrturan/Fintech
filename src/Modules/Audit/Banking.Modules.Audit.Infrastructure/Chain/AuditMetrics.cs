using System.Diagnostics.Metrics;

namespace Banking.Modules.Audit.Infrastructure.Chain;

/// <summary>
/// Whether the last walk along the audit chain found it intact: 1, or 0 when a record was changed, removed or slipped
/// in past the application (4.7). Anything but 1 is an alarm. Before the first walk, and after one that could not
/// finish, there is no value at all: an old 1 would say the chain is fine when nobody knows.
/// </summary>
public sealed class AuditMetrics
{
    public const string MeterName = "Banking.Audit";

    public const string ChainIntact = "banking.audit.chain_intact";

    private const int Unknown = -1;

    private int _intact = Unknown;

    public AuditMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        meters.Create(MeterName).CreateObservableGauge(
            ChainIntact,
            Observe,
            description: "1 if the last verification found the audit chain intact, 0 if it found a break.");
    }

    internal void Verified(AuditChainReport report) => Volatile.Write(ref _intact, report.IsIntact ? 1 : 0);

    internal void NotVerified() => Volatile.Write(ref _intact, Unknown);

    private IEnumerable<Measurement<int>> Observe()
    {
        // Written by the verification job, read by the exporter's thread.
        var intact = Volatile.Read(ref _intact);
        if (intact != Unknown)
        {
            yield return new Measurement<int>(intact);
        }
    }
}
