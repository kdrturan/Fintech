using Banking.Modules.Audit.Domain;

namespace Banking.Modules.Audit.Infrastructure.Chain;

/// <summary>What one walk along the chain found.</summary>
/// <param name="Verified">Linked records found intact, up to the break if there is one.</param>
/// <param name="Unsealed">Records from before the chain existed, at its start.</param>
/// <param name="LastPosition">The position of the last intact record; null if there is none.</param>
/// <param name="LastHash">
/// Its hash, or <see cref="AuditChain.Genesis"/>. Written down outside the database after every run, it also shows
/// records removed from the end, which no later record links to.
/// </param>
/// <param name="BrokenAt">The position of the first record that is not intact; null if every record is.</param>
/// <param name="Problem">What is wrong with that record.</param>
public sealed record AuditChainReport(
    int Verified,
    int Unsealed,
    long? LastPosition,
    byte[] LastHash,
    long? BrokenAt,
    AuditLink? Problem)
{
    public bool IsIntact => BrokenAt is null;

    /// <summary><see cref="LastHash"/> as it is written to the logs.</summary>
    public string LastHashHex => Convert.ToHexString(LastHash);
}
