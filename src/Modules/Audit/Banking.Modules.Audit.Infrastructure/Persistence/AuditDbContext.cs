using Banking.Messaging.Inbox;
using Banking.Modules.Audit.Domain;
using Microsoft.EntityFrameworkCore;

namespace Banking.Modules.Audit.Infrastructure.Persistence;

/// <summary>
/// The Audit module's tables, all in its own <c>audit</c> schema: the records and the inbox of the events they were
/// made from. No other module reads or writes them. See docs/adr/0003.
/// </summary>
public sealed class AuditDbContext(DbContextOptions<AuditDbContext> options) : DbContext(options)
{
    public const string Schema = "audit";

    public DbSet<AuditRecord> Records => Set<AuditRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AuditDbContext).Assembly);
        modelBuilder.AddInbox();
    }
}
