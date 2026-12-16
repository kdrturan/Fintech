using Banking.Messaging;
using Banking.Modules.Audit.Domain;
using Banking.Modules.Audit.Infrastructure.Chain;
using Banking.Modules.Audit.Infrastructure.Messaging;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Audit.Infrastructure;

/// <summary>The Audit module's entry point for the host.</summary>
public static class AuditModule
{
    /// <summary>The consumer's name: its queues are <c>{exchange}.audit</c> and <c>{exchange}.audit.dead</c>.</summary>
    public const string ConsumerName = "audit";

    public static IServiceCollection AddAuditModule(this IServiceCollection services, string connectionString, IConfiguration configuration)
    {
        services.AddDbContext<AuditDbContext>(options => options
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", AuditDbContext.Schema))
            .UseSnakeCaseNamingConvention());

        // Without the key no record can be linked: better to refuse to start than to find out at the first event.
        services.AddOptions<AuditChainOptions>()
            .Bind(configuration.GetSection(AuditChainOptions.SectionName))
            .Validate(options => options.KeyBytes() is not null, "AuditChain:Key must be base64 of at least 32 bytes.")
            .ValidateOnStart();
        services.AddSingleton(provider => new AuditChain(provider.GetRequiredService<IOptions<AuditChainOptions>>().Value.KeyBytes()!));
        services.AddScoped<AuditLog>();

        services.Configure<AuditVerificationOptions>(configuration.GetSection(AuditVerificationOptions.SectionName));
        services.AddScoped<AuditChainVerifier>();
        services.AddSingleton<AuditMetrics>();
        services.AddHostedService<AuditVerificationService>();

        // Every event of every module, including ones no module publishes yet.
        services.AddMessageConsumer<AuditDbContext, AuditHandler>(ConsumerName, AuditHandler.Listens);

        return services;
    }

    /// <summary>Applies pending migrations. Called by Banking.Ops, never by the application; see <c>LedgerModule.MigrateLedgerDatabaseAsync</c>.</summary>
    public static async Task MigrateAuditDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
