using Microsoft.EntityFrameworkCore;

namespace Banking.Messaging.Outbox;

public static class OutboxModelBuilderExtensions
{
    public const string TableName = "outbox";

    /// <summary>
    /// Maps the outbox into the context's own schema. Every module has its own outbox table, written by its own
    /// context: a shared table would mean writing into another module's schema (docs/adr/0003).
    /// </summary>
    public static ModelBuilder AddOutbox(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<OutboxMessage>(message =>
        {
            message.ToTable(TableName);
            message.HasKey(row => row.Id);
            message.Property(row => row.Id).ValueGeneratedNever();
            message.Property(row => row.Type).HasMaxLength(100);
            message.Property(row => row.Payload).HasColumnType("jsonb");
            message.Property(row => row.OccurredAt).HasDefaultValueSql("now()");

            // Version 00 of the format is 55 characters; later versions may add fields at the end.
            message.Property(row => row.TraceParent).HasMaxLength(128);
            message.Property(row => row.LastError).HasMaxLength(OutboxMessage.MaxErrorLength);

            // The relay only ever looks for what is still waiting. Published rows, and rows set aside, stay out of it.
            message.HasIndex(row => row.Id)
                .HasDatabaseName("ix_outbox_unpublished")
                .HasFilter("published_at IS NULL AND failed_at IS NULL");
        });

        return modelBuilder;
    }
}
