using System.Globalization;
using Banking.Web.Authentication;
using Banking.Web.Errors;
using Banking.Web.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Banking.Web.RateLimiting;

/// <summary>Puts an endpoint under a policy of <see cref="RateLimitPolicies"/>, on top of the general limit every endpoint has.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true)]
public sealed class RateLimitAttribute(string policy) : Attribute
{
    public string Policy { get; } = policy;
}

/// <summary>
/// Limits per caller, counted in Valkey (<see cref="BankingRateLimiter"/>). Why not ASP.NET Core's own rate limiting
/// middleware: its limiters count in the process's memory, and a limiter backed by Valkey would have to fit an interface
/// built around waiting in a local queue. What a limit needs here is three questions to Valkey and a decision on what
/// to do when it does not answer, which this middleware asks directly.
/// </summary>
public static class RateLimiting
{
    public const string LimitedErrorCode = "rate_limited";

    public const string UnavailableErrorCode = "rate_limit_unavailable";

    public static IServiceCollection AddBankingRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RateLimitOptions>()
            .Bind(configuration.GetSection(RateLimitOptions.SectionName))
            .Configure(limits => limits.ConnectionString = configuration.GetConnectionString(RateLimitOptions.ConnectionStringName) ?? string.Empty)
            .Validate(limits => !limits.Enabled || !string.IsNullOrWhiteSpace(limits.ConnectionString), $"ConnectionStrings:{RateLimitOptions.ConnectionStringName} must be set while rate limits are enabled.")
            .Validate(limits => limits.Policies.Keys.All(name => RateLimitPolicies.Defaults.Any(policy => policy.Name == name)), "RateLimits:Policies names a policy that does not exist.")
            .Validate(limits => limits.Policies.Values.All(changed => changed.PermitLimit is null or > 0 && (changed.Window is null || changed.Window > TimeSpan.Zero)), "RateLimits:Policies needs positive limits and windows.")
            .ValidateOnStart();

        services.AddSingleton<ValkeyConnection>();
        services.AddSingleton<RateLimitMetrics>();
        services.AddSingleton<BankingRateLimiter>();

        // Readiness, but degraded only: without Valkey sign-in stops (it fails closed), the rest of the bank goes on.
        if (!string.IsNullOrWhiteSpace(configuration.GetConnectionString(RateLimitOptions.ConnectionStringName)))
        {
            services.AddHealthChecks().AddCheck<ValkeyHealthCheck>("valkey", HealthStatus.Degraded, [Health.HealthEndpoints.Ready], TimeSpan.FromSeconds(3));
        }

        return services;
    }

    /// <summary>
    /// Goes after authentication, which says who is calling, so the general limit can count per customer. Health probes
    /// are never limited: an orchestrator that cannot reach them takes the instance out. Neither is an endpoint marked
    /// <see cref="DisableRateLimitingAttribute"/>: only services call those, from inside the bank, as often as their
    /// work needs, and the general limit would count them per address, together with every customer on that address.
    /// </summary>
    public static IApplicationBuilder UseBankingRateLimiting(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (BankingTelemetry.IsHealthProbe(context) || context.GetEndpoint()?.Metadata.GetMetadata<DisableRateLimitingAttribute>() is not null)
            {
                await next(context);
                return;
            }

            var limiter = context.RequestServices.GetRequiredService<BankingRateLimiter>();
            var limits = context.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
            var policies = (context.GetEndpoint()?.Metadata.GetOrderedMetadata<RateLimitAttribute>() ?? [])
                .Select(attribute => attribute.Policy)
                .Append(RateLimitPolicies.General);

            foreach (var name in policies)
            {
                var decision = await limiter.TryAcquireAsync(name, PartitionOf(context, limits.Policy(name)), context.RequestAborted);
                if (!decision.IsAllowed)
                {
                    await Refuse(context, decision).ExecuteResultAsync(new ActionContext(context, context.GetRouteData(), new ActionDescriptor()));
                    return;
                }
            }

            await next(context);
        });

    /// <summary>The address the request came from: behind the gateway the customer's, if the gateway is one of the <see cref="Forwarding.TrustedProxies"/>, and the gateway's own otherwise.</summary>
    public static string AddressOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    /// <summary>The 429 or 503 problem response for a refused request, with <c>Retry-After</c> on a 429.</summary>
    public static ObjectResult Refuse(HttpContext context, RateLimitDecision decision)
    {
        ArgumentNullException.ThrowIfNull(context);

        var limited = decision.Outcome == RateLimitOutcome.Limited;
        var status = limited ? StatusCodes.Status429TooManyRequests : StatusCodes.Status503ServiceUnavailable;
        var seconds = Math.Max(1, (int)Math.Ceiling(decision.RetryAfter.TotalSeconds));
        var problem = context.RequestServices.GetRequiredService<ProblemDetailsFactory>().CreateProblemDetails(
            context,
            statusCode: status,
            title: limited ? "Too many requests." : "The request cannot be checked right now.",
            detail: limited
                ? $"Try again in {seconds.ToString(CultureInfo.InvariantCulture)} second(s)."
                : "Try again shortly.");
        problem.Extensions[ErrorResponses.ErrorCodeKey] = limited ? LimitedErrorCode : UnavailableErrorCode;

        if (limited)
        {
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }

    private static string PartitionOf(HttpContext context, RateLimitPolicy policy) => policy.Partition switch
    {
        RateLimitPartition.Address => $"address:{AddressOf(context)}",
        RateLimitPartition.UserOrAddress => context.User.FindFirst(JwtAuthentication.UserIdClaim)?.Value is { } user
            ? $"user:{user}"
            : $"address:{AddressOf(context)}",
        _ => throw new InvalidOperationException($"Policy {policy.Name} is applied by its endpoint, not by an attribute."),
    };
}
