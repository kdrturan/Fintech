using Banking.Modules.Notifications.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Banking.Modules.Notifications.Infrastructure.Persistence;

internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public const string PositionColumn = "Position";

    public const string CreatedAtColumn = "CreatedAt";

    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("notifications");

        // The database numbers the rows as they are written; the list is ordered by that number. The id is UUIDv7 and
        // grows with time too, but only by the millisecond: two notifications of the same millisecond have no order.
        builder.Property<long>(PositionColumn).UseIdentityAlwaysColumn();
        builder.HasKey(PositionColumn);

        builder.Property(notification => notification.Id).ValueGeneratedNever();
        builder.HasIndex(notification => notification.Id).IsUnique();

        // Read-only properties: EF maps them only when told to.
        builder.Property(notification => notification.UserId);
        builder.Property(notification => notification.MessageId);
        builder.Property(notification => notification.Kind).HasConversion<string>().HasMaxLength(30);
        builder.Property(notification => notification.Text).HasMaxLength(500);
        builder.Property<DateTimeOffset>(CreatedAtColumn).HasDefaultValueSql("now()");

        builder.Property(notification => notification.DeliveryError).HasMaxLength(Notification.MaxDeliveryErrorLength);

        // The delivery only ever looks for what still waits; delivered rows and rows set aside stay out of this index.
        builder.HasIndex(PositionColumn)
            .HasDatabaseName("ix_notifications_undelivered")
            .HasFilter("delivered_at IS NULL AND delivery_set_aside_at IS NULL");

        // GET /notifications reads one user's rows, newest first, a page at a time: this index walks backwards from the cursor.
        builder.HasIndex(nameof(Notification.UserId), PositionColumn);
    }
}
