using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Banking.Web.Health;

/// <summary>
/// Two questions a load balancer or an orchestrator asks, with two different consequences:
/// <list type="bullet">
/// <item><c>/health/live</c>: is the process alive? No dependency is checked. A "no" gets the instance restarted, and
/// restarting it would not bring back a database that is down.</item>
/// <item><c>/health/ready</c>: may it get requests? A "no" (503) takes the instance out of rotation. Only what a request
/// cannot do without counts; a check registered with <see cref="HealthStatus.Degraded"/> as its failure status reports
/// trouble without turning traffic away.</item>
/// </list>
/// <c>/health</c> stays as it was, the liveness check.
/// </summary>
public static class HealthEndpoints
{
    /// <summary>Checks with this tag decide readiness.</summary>
    public const string Ready = "ready";

    /// <summary>The database: without it no request can be served.</summary>
    public static IServiceCollection AddBankingHealthChecks(this IServiceCollection services, string connectionString)
    {
        services.AddHealthChecks()
            .AddCheck(
                "postgresql",
                new PostgresHealthCheck(connectionString),
                HealthStatus.Unhealthy,
                [Ready],
                TimeSpan.FromSeconds(3));
        services.AddSingleton<IHealthCheckPublisher, HealthMetrics>();

        return services;
    }

    public static IEndpointRouteBuilder MapBankingHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        var live = new HealthCheckOptions { Predicate = _ => false };
        endpoints.MapHealthChecks("/health", live).AllowAnonymous();
        endpoints.MapHealthChecks("/health/live", live).AllowAnonymous();
        endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(Ready) }).AllowAnonymous();
        return endpoints;
    }
}
