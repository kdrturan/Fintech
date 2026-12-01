namespace Banking.Modules.Audit.Infrastructure.Chain;

public sealed class AuditVerificationOptions
{
    public const string SectionName = "AuditVerification";

    /// <summary>Tests switch the background loop off and run <see cref="AuditChainVerifier"/> themselves.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Each run reads the whole chain; nothing is lost by waiting, only noticed later.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    public int BatchSize { get; set; } = 1000;
}
