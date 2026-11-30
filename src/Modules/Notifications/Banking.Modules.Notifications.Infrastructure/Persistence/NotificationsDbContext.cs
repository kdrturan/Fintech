using Banking.Messaging.Inbox;
using Banking.Modules.Notifications.Domain;
using Microsoft.EntityFrameworkCore;

namespace Banking.Modules.Notifications.Infrastructure.Persistence;

/// <summary>
/// The Notifications module's tables, all in its own <c>notifications</c> schema: the notifications and the inbox of the
/// events they were made from. No other module reads or writes them. See docs/adr/0003.
/// </summary>
public sealed class NotificationsDbContext(DbContextOptions<NotificationsDbContext> options) : DbContext(options)
{
    public const string Schema = "notifications";

    public DbSet<Notification> Notifications => Set<Notification>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(NotificationsDbContext).Assembly);
        modelBuilder.AddInbox();
    }
}
