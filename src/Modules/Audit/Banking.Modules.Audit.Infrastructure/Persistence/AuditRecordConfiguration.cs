using Banking.Modules.Audit.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Banking.Modules.Audit.Infrastructure.Persistence;

internal sealed class AuditRecordConfiguration : IEntityTypeConfiguration<AuditRecord>
{
    public const string TableName = "records";

    public const string PositionColumn = "Position";

    public void Configure(EntityTypeBuilder<AuditRecord> builder)
    {
        builder.ToTable(TableName);

        // The order in which Audit wrote the records, numbered by the database. The hash chain of 4.7 links each record
        // to the one before it in this order.
        builder.Property<long>(PositionColumn).UseIdentityAlwaysColumn();
        builder.HasKey(PositionColumn);

        // The inbox already stops a second delivery; this stops a second record of one event even if the inbox were bypassed.
        builder.Property(record => record.MessageId);
        builder.HasIndex(record => record.MessageId).IsUnique();

        // Read-only properties: EF maps them only when told to.
        builder.Property(record => record.EventType).HasMaxLength(100);
        builder.Property(record => record.OccurredAt);
        builder.Property(record => record.ActorId);
        builder.Property(record => record.UserId);
        builder.Property(record => record.Subject).HasMaxLength(100);
        builder.Property(record => record.Payload).HasColumnType("jsonb");
        builder.Property<DateTimeOffset>("RecordedAt").HasDefaultValueSql("now()");
    }
}
