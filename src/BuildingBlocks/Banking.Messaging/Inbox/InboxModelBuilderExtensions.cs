using Microsoft.EntityFrameworkCore;

namespace Banking.Messaging.Inbox;

public static class InboxModelBuilderExtensions
{
    public const string TableName = "inbox";

    /// <summary>
    /// Maps the inbox into the context's own schema, next to the data the module's consumer changes: the inbox row and
    /// the change must be stored in one transaction, so they live in one database and one context.
    /// </summary>
    public static ModelBuilder AddInbox(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<InboxMessage>(message =>
        {
            message.ToTable(TableName);
            message.HasKey(row => new { row.MessageId, row.Consumer });

            // Named here, not left to the naming convention: InboxProcessor writes these columns with SQL.
            message.Property(row => row.MessageId).HasColumnName("message_id");
            message.Property(row => row.Consumer).HasColumnName("consumer").HasMaxLength(100);
            message.Property(row => row.Type).HasColumnName("type").HasMaxLength(100);
            message.Property(row => row.HandledAt).HasColumnName("handled_at").HasDefaultValueSql("now()");
        });

        return modelBuilder;
    }
}
