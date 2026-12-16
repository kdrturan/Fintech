using Banking.Modules.Audit.Infrastructure;
using Banking.Modules.Identity.Infrastructure;
using Banking.Modules.Ledger.Infrastructure;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Transfers.Infrastructure;
using Banking.Web.Idempotency;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.Ops;

/// <summary>
/// Applies every pending migration of a database, module by module. The connection string is the owner's, not the
/// application's: the application may not change a table (5.6). The applications never migrate by themselves: several
/// instances start at once, and they do not hold the rights. Safe to run again; EF Core takes a lock, so two runs at once
/// wait for each other. The tests make their databases with this too, so a deployment runs what the tests ran.
/// </summary>
public static class DatabaseMigration
{
    private static readonly IConfiguration NoSettings = new ConfigurationBuilder().Build();

    public static async Task MigrateBankAsync(string owner, CancellationToken cancellationToken)
    {
        await using var services = new ServiceCollection()
            .AddIdempotency(owner)
            .AddIdentityModule(owner, NoSettings)
            .AddLedgerModule(owner, NoSettings)
            .AddTransfersModule(owner, NoSettings)
            .AddAuditModule(owner, NoSettings)
            .BuildServiceProvider();

        await services.MigrateIdempotencyDatabaseAsync(cancellationToken);
        await services.MigrateIdentityDatabaseAsync(cancellationToken);
        await services.MigrateLedgerDatabaseAsync(cancellationToken);
        await services.MigrateTransfersDatabaseAsync(cancellationToken);
        await services.MigrateAuditDatabaseAsync(cancellationToken);
    }

    public static async Task MigrateNotificationsAsync(string owner, CancellationToken cancellationToken)
    {
        await using var services = new ServiceCollection()
            .AddNotificationsModule(owner, NoSettings)
            .BuildServiceProvider();

        await services.MigrateNotificationsDatabaseAsync(cancellationToken);
    }
}
