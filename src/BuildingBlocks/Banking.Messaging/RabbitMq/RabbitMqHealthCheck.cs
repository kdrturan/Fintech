using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Banking.Messaging.RabbitMq;

/// <summary>
/// Asks the publishing connection the relays use, instead of opening a connection of its own: a probe every few seconds
/// would mean a new connection every few seconds, which RabbitMQ handles badly, and it would not say whether the
/// application's own connection works. Registered as degraded, not unhealthy: requests do not need the broker (the
/// events wait in the outbox, ADR 0022), so a broker that is down must not take every instance out of rotation.
/// </summary>
internal sealed class RabbitMqHealthCheck([FromKeyedServices(RabbitMqConnection.Publishing)] RabbitMqConnection connection) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var opened = await connection.GetAsync(cancellationToken);
            return opened.IsOpen
                ? HealthCheckResult.Healthy()
                : new HealthCheckResult(context.Registration.FailureStatus, "The connection to RabbitMQ is closed.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "RabbitMQ is not reachable.", exception);
        }
    }
}
