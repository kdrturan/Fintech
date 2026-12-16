using System.Reflection;
using Banking.Messaging;
using Banking.Modules.Transfers.Application;
using Banking.Modules.Transfers.Application.Abstractions;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Banking.Modules.Transfers.Infrastructure.Recovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.Modules.Transfers.Infrastructure;

/// <summary>The Transfers module's entry point for the host.</summary>
public static class TransfersModule
{
    /// <summary>Lets the host register the module's MediatR handlers without referencing the Application project.</summary>
    public static Assembly ApplicationAssembly => typeof(CreateTransferHandler).Assembly;

    public static IServiceCollection AddTransfersModule(this IServiceCollection services, string connectionString, IConfiguration configuration)
    {
        services.AddDbContext<TransfersDbContext>(options => options
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", TransfersDbContext.Schema))
            .UseSnakeCaseNamingConvention());

        services.AddScoped<ITransferRepository, TransferRepository>();
        services.AddSingleton<TransferMetrics>();

        services.AddOptions<TransferRecoveryOptions>()
            .Bind(configuration.GetSection(TransferRecoveryOptions.SectionName))
            .Validate(recovery => recovery.Interval > TimeSpan.Zero, "TransferRecovery:Interval must be positive.")
            .Validate(recovery => recovery.StuckAfter > TimeSpan.Zero, "TransferRecovery:StuckAfter must be positive.")
            .Validate(recovery => recovery.BatchSize is > 0 and <= TransferRecoveryOptions.MaxBatchSize, $"TransferRecovery:BatchSize must be between 1 and {TransferRecoveryOptions.MaxBatchSize}.")
            .Validate(recovery => recovery.MaxAttempts is > 0 and <= 100, "TransferRecovery:MaxAttempts must be between 1 and 100.")
            .ValidateOnStart();
        services.AddScoped<StuckTransferRecovery>();
        services.AddHostedService<TransferRecoveryService>();

        // Publishes TransferCompleted and TransferFailed from transfers.outbox.
        services.AddOutboxRelay<TransfersDbContext>();

        return services;
    }

    /// <summary>Applies pending migrations. Called by Banking.Ops, never by the application; see <c>LedgerModule.MigrateLedgerDatabaseAsync</c>.</summary>
    public static async Task MigrateTransfersDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TransfersDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
