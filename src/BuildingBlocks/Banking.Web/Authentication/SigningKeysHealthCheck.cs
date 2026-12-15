using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Banking.Web.Authentication;

/// <summary>
/// Has a service that only checks tokens read the issuer's keys yet? Without them it would refuse every customer as if
/// their token were bad. Once read they stay: the configuration manager answers from its cache, also while the issuer is
/// down, so a later outage of Identity does not take this service out with it. Asking also fetches them, so an instance
/// that reports ready has its keys before its first request.
/// </summary>
internal sealed class SigningKeysHealthCheck(SigningKeySource source) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (source.Jwks is null)
        {
            return HealthCheckResult.Healthy();
        }

        // An issuer that cannot be reached throws; the health check service reports that as this check's failure.
        var issuer = await source.Jwks.GetConfigurationAsync(cancellationToken);
        return issuer.SigningKeys.Count > 0
            ? HealthCheckResult.Healthy()
            : new HealthCheckResult(context.Registration.FailureStatus, "The issuer publishes no signing keys.");
    }
}
