using Banking.Modules.Audit.Domain;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Banking.Modules.Audit.Infrastructure.Chain;

/// <summary>Adds records to the end of the chain, one writer at a time across every instance of the application.</summary>
internal sealed class AuditLog(AuditDbContext db, AuditChain chain)
{
    // Any number will do, as long as nothing else locks the same one. Spells "AUDIT" in ASCII.
    private const long ChainLock = 0x41_55_44_49_54;

    /// <summary>
    /// Links <paramref name="record"/> to the last record and adds it to the context. Must run inside the transaction that
    /// saves it: the lock is held until that transaction ends.
    /// </summary>
    public async Task AppendAsync(AuditRecord record, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            // Outside a transaction the lock would be released as soon as it was taken.
            throw new InvalidOperationException("A record is appended inside the transaction that saves it.");
        }

        // Two writers reading the same last record would both link to it, and the chain would fork. The lock lets one
        // through at a time, until its commit, so the next one reads the record the first one wrote. It also makes the
        // order of the positions the order of the commits, which the verification relies on.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({ChainLock})", cancellationToken);

        var previous = await db.Records
            .OrderByDescending(last => EF.Property<long>(last, AuditRecordConfiguration.PositionColumn))
            .Select(last => last.Hash)
            .FirstOrDefaultAsync(cancellationToken);

        // No record yet, or only records from before the chain existed: this one starts it.
        chain.Append(record, previous ?? AuditChain.Genesis);
        db.Records.Add(record);
    }
}
