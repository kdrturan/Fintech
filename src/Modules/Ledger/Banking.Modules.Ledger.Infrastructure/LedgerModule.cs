using System.Reflection;
using Banking.Messaging;
using Banking.Modules.Ledger.Application;
using Banking.Modules.Ledger.Application.Abstractions;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.Modules.Ledger.Infrastructure.Reconciliation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.Modules.Ledger.Infrastructure;

/// <summary>The Ledger module's entry point for the host: everything it registers and owns.</summary>
public static class LedgerModule
{
    /// <summary>Lets the host register the module's MediatR handlers without referencing the Application project.</summary>
    public static Assembly ApplicationAssembly => typeof(LedgerApi).Assembly;

    public static IServiceCollection AddLedgerModule(this IServiceCollection services, string connectionString, IConfiguration configuration)
    {
        services.AddDbContext<LedgerDbContext>(options => options
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", LedgerDbContext.Schema))
            .UseSnakeCaseNamingConvention());

        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<IAccountEntryReader, AccountEntryReader>();
        services.AddScoped<ILedgerPoster, LedgerPoster>();
        services.AddScoped<ILedgerApi, LedgerApi>();

        // Publishes AccountOpened, AccountCredited, AccountDebited and CashDeposited from ledger.outbox.
        services.AddOutboxRelay<LedgerDbContext>();

        // Once a night: are the entries balanced, the stored balances their postings, the books in balance (5.9)?
        services.AddOptions<ReconciliationOptions>()
            .Bind(configuration.GetSection(ReconciliationOptions.SectionName))
            .Validate(reconciliation => reconciliation.Zone() is not null, "Reconciliation:TimeZone must be a time zone this machine knows, such as Europe/Istanbul.")
            .Validate(reconciliation => reconciliation.RunAt >= TimeSpan.Zero && reconciliation.RunAt < TimeSpan.FromDays(1), "Reconciliation:RunAt must be a time of day, from 00:00:00 up to 23:59:59.")
            .Validate(reconciliation => reconciliation.Interval > TimeSpan.Zero && reconciliation.Interval <= TimeSpan.FromHours(1), "Reconciliation:Interval must be positive and at most an hour.")
            .Validate(reconciliation => reconciliation.BatchSize is > 0 and <= ReconciliationOptions.MaxBatchSize, $"Reconciliation:BatchSize must be between 1 and {ReconciliationOptions.MaxBatchSize}.")
            .ValidateOnStart();
        services.AddScoped<LedgerReconciliation>();
        services.AddSingleton<ReconciliationMetrics>();
        services.AddHostedService<ReconciliationService>();

        return services;
    }

    /// <summary>
    /// Applies pending migrations. Called by <c>Banking.Ops database migrate</c>, as the owner of the tables and as a step
    /// of its own; the application never calls it. See docs/adr/0010.
    /// </summary>
    public static async Task MigrateLedgerDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<LedgerDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
