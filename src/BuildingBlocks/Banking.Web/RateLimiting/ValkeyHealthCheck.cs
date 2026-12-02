using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace Banking.Web.RateLimiting;

/// <summary>Asks the application's own connection, as the RabbitMQ check does, with a PING.</summary>
internal sealed class ValkeyHealthCheck(ValkeyConnection valkey) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var database = await valkey.GetDatabaseAsync(cancellationToken);
            await database.PingAsync();
            return HealthCheckResult.Healthy();
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Valkey is not reachable.", exception);
        }
    }
}
