using Banking.Messaging;
using Banking.Modules.Audit.Infrastructure.Messaging;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.Modules.Audit.Infrastructure;

/// <summary>The Audit module's entry point for the host.</summary>
public static class AuditModule
{
    /// <summary>The consumer's name: its queues are <c>{exchange}.audit</c> and <c>{exchange}.audit.dead</c>.</summary>
    public const string ConsumerName = "audit";

    public static IServiceCollection AddAuditModule(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<AuditDbContext>(options => options
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", AuditDbContext.Schema))
            .UseSnakeCaseNamingConvention());

        // Every event of every module, including ones no module publishes yet.
        services.AddMessageConsumer<AuditDbContext, AuditHandler>(ConsumerName, AuditHandler.Listens);

        return services;
    }

    /// <summary>Applies pending migrations. Only tests call this; see <c>LedgerModule.MigrateLedgerDatabaseAsync</c>.</summary>
    public static async Task MigrateAuditDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
