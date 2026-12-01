using Banking.Modules.Audit.Domain;

namespace Banking.Modules.Audit.Infrastructure.Chain;

/// <summary>The key of the audit chain. The application refuses to start without a valid one.</summary>
public sealed class AuditChainOptions
{
    public const string SectionName = "AuditChain";

    /// <summary>
    /// Base64 of at least <see cref="AuditChain.MinimumKeySize"/> random bytes. Never in the repository, and never in the
    /// database the chain protects: whoever has both could rewrite the records and their hashes.
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The key as bytes, or null if it is missing, not base64, or too short.</summary>
    public byte[]? KeyBytes()
    {
        var bytes = new byte[Key.Length];
        return Convert.TryFromBase64String(Key, bytes, out var written) && written >= AuditChain.MinimumKeySize
            ? bytes[..written]
            : null;
    }
}
