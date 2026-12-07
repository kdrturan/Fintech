using Banking.Messaging.Inbox;
using Banking.Messaging.Outbox;
using Banking.Messaging.RabbitMq;
using Banking.SharedKernel.Cleanup;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Banking.Messaging;

public static class MessagingModule
{
    /// <summary>The tag of the checks that decide readiness; the same value as <c>Banking.Web.Health.HealthEndpoints.Ready</c>.</summary>
    public const string ReadinessTag = "ready";

    /// <summary>
    /// The broker connections and the relay and consumer settings, once for the whole application. Settings are checked when the
    /// application starts, not here, so tools that build the host without running it (<c>dotnet ef</c>) work without them.
    /// </summary>
    public static IServiceCollection AddMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OutboxRelayOptions>()
            .Bind(configuration.GetSection(OutboxRelayOptions.SectionName))
            .Validate(relay => relay.Interval > TimeSpan.Zero, "OutboxRelay:Interval must be positive.")
            .Validate(relay => relay.BatchSize is > 0 and <= OutboxRelayOptions.MaxBatchSize, $"OutboxRelay:BatchSize must be between 1 and {OutboxRelayOptions.MaxBatchSize}.")
            .Validate(relay => relay.MaxAttempts is > 0 and <= 100, "OutboxRelay:MaxAttempts must be between 1 and 100.")
            .Validate(relay => relay.RetryDelay >= TimeSpan.Zero && relay.RetryDelay <= TimeSpan.FromHours(1), "OutboxRelay:RetryDelay must be between 0 and 1 hour.")
            .ValidateOnStart();

        services.AddOptions<RabbitMqOptions>()
            .Bind(configuration.GetSection(RabbitMqOptions.SectionName))
            .Configure(rabbit => rabbit.ConnectionString = configuration.GetConnectionString(RabbitMqOptions.ConnectionStringName) ?? string.Empty)
            .Validate(rabbit => IsAmqpUri(rabbit.ConnectionString), $"ConnectionStrings:{RabbitMqOptions.ConnectionStringName} must be an amqp:// or amqps:// URI.")
            .Validate(rabbit => !string.IsNullOrWhiteSpace(rabbit.Exchange), "RabbitMq:Exchange must be set.")
            .ValidateOnStart();

        services.AddOptions<MessageConsumerOptions>()
            .Bind(configuration.GetSection(MessageConsumerOptions.SectionName))
            .Validate(consumers => consumers.Prefetch is > 0 and <= MessageConsumerOptions.MaxPrefetch, $"MessageConsumers:Prefetch must be between 1 and {MessageConsumerOptions.MaxPrefetch}.")
            .Validate(consumers => consumers.RetryInterval > TimeSpan.Zero, "MessageConsumers:RetryInterval must be positive.")
            .Validate(consumers => consumers.RetryDelay >= TimeSpan.Zero && consumers.RetryDelay <= TimeSpan.FromMinutes(1), "MessageConsumers:RetryDelay must be between 0 and 1 minute.")
            .Validate(consumers => consumers.DeadLetterRetention > TimeSpan.Zero, "MessageConsumers:DeadLetterRetention must be positive.")
            .ValidateOnStart();

        // The inbox must remember a message for longer than a copy of it can wait in a dead letter queue: a copy sent back
        // from there after the inbox forgot it would be handled a second time.
        services.AddOptions<CleanupOptions>()
            .Validate<IOptions<MessageConsumerOptions>>(
                (cleanup, consumers) => cleanup.InboxRetention > consumers.Value.DeadLetterRetention,
                "Cleanup:InboxRetention must be longer than MessageConsumers:DeadLetterRetention.")
            .ValidateOnStart();

        services.AddKeyedSingleton(RabbitMqConnection.Publishing, (provider, _) =>
            new RabbitMqConnection(provider.GetRequiredService<IOptions<RabbitMqOptions>>(), RabbitMqConnection.Publishing));
        services.AddKeyedSingleton(RabbitMqConnection.Consuming, (provider, _) =>
            new RabbitMqConnection(provider.GetRequiredService<IOptions<RabbitMqOptions>>(), RabbitMqConnection.Consuming));

        services.AddSingleton<MessagingMetrics>();

        // Part of readiness, but only as degraded: requests do not need the broker.
        services.AddHealthChecks().AddCheck<RabbitMqHealthCheck>("rabbitmq", HealthStatus.Degraded, [ReadinessTag], TimeSpan.FromSeconds(3));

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
        services.AddScoped<ICleanupJob, OutboxCleanup<TContext>>();
        services.AddHostedService<OutboxRelayService<TContext>>();
        return services;
    }

    /// <summary>
    /// Gives a module a consumer: a queue on the events exchange bound to <paramref name="bindings"/>, its dead letter
    /// queue, a subscription for the lifetime of the application, and <typeparamref name="THandler"/> to handle each
    /// message once, with the context's inbox (<c>modelBuilder.AddInbox()</c>). One consumer per context.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="name">Names the queues and the inbox rows: lower case letters, digits and underscores.</param>
    /// <param name="bindings">Routing key patterns, such as <c>transfers.#</c>.</param>
    public static IServiceCollection AddMessageConsumer<TContext, THandler>(this IServiceCollection services, string name, params string[] bindings)
        where TContext : DbContext
        where THandler : class, IMessageHandler<TContext>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(bindings);
        if (!name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_') || name is "unrouted" or "dead")
        {
            throw new ArgumentException($"'{name}' is not a consumer name: use lower case letters, digits and underscores.", nameof(name));
        }

        if (bindings.Length == 0)
        {
            throw new ArgumentException("A consumer needs at least one binding.", nameof(bindings));
        }

        services.AddSingleton(new ConsumerSettings<TContext>(name, bindings));
        services.AddScoped<IMessageHandler<TContext>, THandler>();
        services.AddScoped<InboxProcessor<TContext>>();
        services.AddScoped<ICleanupJob, InboxCleanup<TContext>>();
        services.AddSingleton<RabbitMqConsumer<TContext>>();
        services.AddHostedService<MessageConsumerService<TContext>>();
        return services;
    }

    private static bool IsAmqpUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "amqp" or "amqps";
}
