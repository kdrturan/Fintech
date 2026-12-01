using Banking.Modules.Audit.Domain;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Audit.Infrastructure.Chain;

/// <summary>
/// Walks the chain from its first record to its last and recomputes every hash: the check that notices what the triggers
/// could not stop. Reads in batches, in the order of the positions, and stops at the first record that is not intact.
/// </summary>
public sealed class AuditChainVerifier(AuditDbContext db, AuditChain chain, IOptions<AuditVerificationOptions> options)
{
    public async Task<AuditChainReport> VerifyAsync(CancellationToken cancellationToken)
    {
        var batchSize = options.Value.BatchSize;
        var previous = AuditChain.Genesis;
        long? lastPosition = null;
        var verified = 0;
        var unsealed = 0;
        var after = 0L;

        while (true)
        {
            var batch = await db.Records
                .AsNoTracking()
                .Where(record => EF.Property<long>(record, AuditRecordConfiguration.PositionColumn) > after)
                .OrderBy(record => EF.Property<long>(record, AuditRecordConfiguration.PositionColumn))
                .Select(record => new { Position = EF.Property<long>(record, AuditRecordConfiguration.PositionColumn), Record = record })
                .Take(batchSize)
                .ToListAsync(cancellationToken);

            if (batch.Count == 0)
            {
                return new AuditChainReport(verified, unsealed, lastPosition, previous, BrokenAt: null, Problem: null);
            }

            foreach (var row in batch)
            {
                var link = chain.Check(row.Record, previous);

                // Records from before the chain existed are counted, not judged; once the chain has begun, every record
                // must be in it.
                if (link == AuditLink.Unsealed && lastPosition is null)
                {
                    unsealed++;
                    continue;
                }

                if (link != AuditLink.Intact)
                {
                    return new AuditChainReport(verified, unsealed, lastPosition, previous, row.Position, link);
                }

                previous = row.Record.Hash!;
                lastPosition = row.Position;
                verified++;
            }

            after = batch[^1].Position;
        }
    }
}
