using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.Messaging;

public static class MessagingModule
{
    /// <summary>
    /// The broker connection and the relay settings, once for the whole application. Settings are checked when the
    /// application starts, not here, so tools that build the host without running it (<c>dotnet ef</c>) work without them.
    /// </summary>
    public static IServiceCollection AddMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OutboxRelayOptions>()
            .Bind(configuration.GetSection(OutboxRelayOptions.SectionName))
            .Validate(relay => relay.Interval > TimeSpan.Zero, "OutboxRelay:Interval must be positive.")
            .Validate(relay => relay.BatchSize is > 0 and <= OutboxRelayOptions.MaxBatchSize, $"OutboxRelay:BatchSize must be between 1 and {OutboxRelayOptions.MaxBatchSize}.")
            .ValidateOnStart();

        services.AddOptions<RabbitMqOptions>()
            .Bind(configuration.GetSection(RabbitMqOptions.SectionName))
            .Configure(rabbit => rabbit.ConnectionString = configuration.GetConnectionString(RabbitMqOptions.ConnectionStringName) ?? string.Empty)
            .Validate(rabbit => IsAmqpUri(rabbit.ConnectionString), $"ConnectionStrings:{RabbitMqOptions.ConnectionStringName} must be an amqp:// or amqps:// URI.")
            .Validate(rabbit => !string.IsNullOrWhiteSpace(rabbit.Exchange), "RabbitMq:Exchange must be set.")
            .ValidateOnStart();

        services.AddSingleton<RabbitMqConnection>();

        return services;
    }

    /// <summary>
    /// Publishes a module's outbox. Each module that writes events calls this once for its context, and gets a relay
    /// loop of its own and a publisher of its own, with its own broker channel.
    /// </summary>
    public static IServiceCollection AddOutboxRelay<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        services.AddSingleton<IOutboxPublisher<TContext>, RabbitMqOutboxPublisher<TContext>>();
        services.AddScoped<OutboxRelay<TContext>>();
        services.AddHostedService<OutboxRelayService<TContext>>();
        return services;
    }

    private static bool IsAmqpUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "amqp" or "amqps";
}
