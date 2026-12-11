using System.Reflection;
using Banking.Messaging;
using Banking.Modules.Notifications.Application;
using Banking.Modules.Notifications.Application.Abstractions;
using Banking.Modules.Notifications.Infrastructure.Delivery;
using Banking.Modules.Notifications.Infrastructure.Messaging;
using Banking.Modules.Notifications.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.Modules.Notifications.Infrastructure;

/// <summary>The Notifications module's entry point for the host.</summary>
public static class NotificationsModule
{
    /// <summary>The consumer's name: its queues are <c>{exchange}.notifications</c> and <c>{exchange}.notifications.dead</c>.</summary>
    public const string ConsumerName = "notifications";

    /// <summary>Lets the host register the module's MediatR handlers without referencing the Application project.</summary>
    public static Assembly ApplicationAssembly => typeof(ListNotificationsHandler).Assembly;

    public static IServiceCollection AddNotificationsModule(this IServiceCollection services, string connectionString, IConfiguration configuration)
    {
        services.AddDbContext<NotificationsDbContext>(options => options
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", NotificationsDbContext.Schema))
            .UseSnakeCaseNamingConvention());

        services.AddScoped<INotificationReader, NotificationReader>();

        // Money in and out of a customer's accounts, a rejected transfer, a session closed for a reused token.
        services.AddMessageConsumer<NotificationsDbContext, NotificationsHandler>(ConsumerName, NotificationsHandler.Listens);

        // Sends what the consumer stored, after its commit.
        services.AddNotificationDelivery(configuration);

        return services;
    }

    private static void AddNotificationDelivery(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<NotificationDeliveryOptions>()
            .Bind(configuration.GetSection(NotificationDeliveryOptions.SectionName))
            .Validate(delivery => delivery.Interval > TimeSpan.Zero, "NotificationDelivery:Interval must be positive.")
            .Validate(delivery => delivery.BatchSize is > 0 and <= NotificationDeliveryOptions.MaxBatchSize, $"NotificationDelivery:BatchSize must be between 1 and {NotificationDeliveryOptions.MaxBatchSize}.")
            .Validate(delivery => delivery.MaxAttempts is > 0 and <= 20, "NotificationDelivery:MaxAttempts must be between 1 and 20.")
            .Validate(delivery => delivery.RetryDelay > TimeSpan.Zero && delivery.RetryDelay <= TimeSpan.FromHours(1), "NotificationDelivery:RetryDelay must be positive and at most 1 hour.")
            .ValidateOnStart();

        services.AddOptions<SmtpOptions>()
            .Bind(configuration.GetSection(SmtpOptions.SectionName))
            .Validate(smtp => !string.IsNullOrWhiteSpace(smtp.Host) && smtp.Port is > 0 and <= 65535, "Smtp:Host and Smtp:Port must name a mail server.")
            .Validate(smtp => smtp.HasUsableFrom(), "Smtp:From must be an e-mail address, such as Banking <no-reply@bank.example>.")
            .Validate(smtp => smtp.Timeout > TimeSpan.Zero && smtp.Timeout <= TimeSpan.FromMinutes(1), "Smtp:Timeout must be positive and at most 1 minute.")
            .Validate(smtp => Enum.IsDefined(smtp.Security), "Smtp:Security must be StartTls, TlsOnConnect or None.")
            .Validate(smtp => smtp.Security != SmtpSecurity.None || string.IsNullOrEmpty(smtp.UserName), "Smtp:UserName needs an encrypted connection: without one the password could be read on the way.")
            .ValidateOnStart();

        services.AddSingleton<NotificationMetrics>();
        services.AddSingleton<IRecipientDirectory, PlaceholderRecipientDirectory>();
        services.AddScoped<INotificationSender, SmtpNotificationSender>();
        services.AddScoped<NotificationDelivery>();
        services.AddHostedService<NotificationDeliveryService>();
    }

    /// <summary>Applies pending migrations. Only tests call this; see <c>LedgerModule.MigrateLedgerDatabaseAsync</c>.</summary>
    public static async Task MigrateNotificationsDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotificationsDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
