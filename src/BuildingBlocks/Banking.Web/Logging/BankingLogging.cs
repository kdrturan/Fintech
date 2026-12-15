using Banking.Web.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Context;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace Banking.Web.Logging;

/// <summary>
/// Serilog under <c>ILogger</c>: the code keeps writing through <c>ILogger</c> and <c>[LoggerMessage]</c>, and Serilog
/// decides what happens to an event after that.
/// <list type="bullet">
/// <item>Every event goes through <see cref="SensitiveDataMasking"/> before any sink sees it.</item>
/// <item>The console gets readable lines in development and one JSON object per line elsewhere, for a log collector.</item>
/// <item>With <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> set (the standard OpenTelemetry setting), events also go over OTLP to
/// whatever listens there: the Aspire Dashboard locally.</item>
/// <item>Levels come from the <c>Serilog:MinimumLevel</c> section of the configuration.</item>
/// </list>
/// Every event carries the trace and span id of the operation it belongs to, which is what ties a log line to the request
/// that wrote it.
/// </summary>
public static class BankingLogging
{
    /// <summary>
    /// This process, among the instances of the service. The logs (Serilog's sink) and the traces and metrics (the
    /// OpenTelemetry SDK) must say the same, or a receiver shows them as two instances: the SDK makes one up by itself.
    /// </summary>
    public static string ServiceInstanceId { get; } = Guid.NewGuid().ToString();

    /// <summary>The standard OpenTelemetry setting; the OpenTelemetry SDK reads the same one.</summary>
    public const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

    public const string UserIdProperty = "UserId";

    public const string RouteProperty = "Route";

    /// <param name="services">The application's services.</param>
    /// <param name="serviceName">What this process is called wherever its telemetry arrives; the same as in <c>AddBankingTelemetry</c>.</param>
    public static IServiceCollection AddBankingLogging(this IServiceCollection services, string serviceName)
    {
        // The static Log.Logger is left alone: in tests several hosts run side by side, each with a logger of its own.
        services.AddSerilog(
            (provider, logger) =>
            {
                var configuration = provider.GetRequiredService<IConfiguration>();
                var environment = provider.GetRequiredService<IHostEnvironment>();

                logger
                    .ReadFrom.Configuration(configuration)
                    .ReadFrom.Services(provider)
                    .Enrich.FromLogContext()
                    // Last, so that it sees every property the enrichers before it added.
                    .Enrich.With<SensitiveDataMasking>();

                if (environment.IsDevelopment())
                {
                    logger.WriteTo.Console(
                        outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} <{SourceContext}>{NewLine}{Exception}",
                        formatProvider: System.Globalization.CultureInfo.InvariantCulture);
                }
                else
                {
                    logger.WriteTo.Console(new RenderedCompactJsonFormatter());
                }

                if (!string.IsNullOrWhiteSpace(configuration[OtlpEndpointKey]))
                {
                    logger.WriteTo.OpenTelemetry(
                        options =>
                        {
                            options.ResourceAttributes["service.name"] = serviceName;
                            options.ResourceAttributes["service.instance.id"] = ServiceInstanceId;
                            options.ResourceAttributes["deployment.environment.name"] = environment.EnvironmentName;
                        },
                        // OTEL_EXPORTER_OTLP_ENDPOINT, _PROTOCOL, _HEADERS, OTEL_SERVICE_NAME and the rest, from the
                        // configuration: environment variables, launchSettings.json or appsettings alike.
                        key => configuration[key]);
                }
            },
            preserveStaticLogger: true);

        return services;
    }

    /// <summary>
    /// One event per request, written when the response is complete: method, path without the query string, route,
    /// status code, duration and the signed-in user's id. It takes the place of the framework's own request lines.
    /// Goes first in the pipeline, so that it times everything after it.
    /// </summary>
    public static IApplicationBuilder UseBankingRequestLogging(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var logger = app.ApplicationServices.GetRequiredService<Serilog.ILogger>();
        return app.UseSerilogRequestLogging(options =>
        {
            options.Logger = logger;
            options.GetLevel = RequestLevel;
            options.EnrichDiagnosticContext = (diagnostics, context) =>
            {
                if (context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } route })
                {
                    diagnostics.Set(RouteProperty, route);
                }

                if (context.User.FindFirst(JwtAuthentication.UserIdClaim)?.Value is { } userId)
                {
                    diagnostics.Set(UserIdProperty, userId);
                }
            };
        });
    }

    /// <summary>
    /// Adds the signed-in user's id to every event written while the request is handled. Goes right after
    /// authentication: before it, the user is not known yet.
    /// </summary>
    public static IApplicationBuilder UseUserLogContext(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var userId = context.User.FindFirst(JwtAuthentication.UserIdClaim)?.Value;
            if (userId is null)
            {
                await next(context);
                return;
            }

            using (LogContext.PushProperty(UserIdProperty, userId))
            {
                await next(context);
            }
        });

    /// <summary>
    /// A failed request is an error. Health probes come every few seconds and say nothing new, so they are verbose:
    /// a failing check is logged by the health check service itself.
    /// </summary>
    internal static LogEventLevel RequestLevel(HttpContext context, double elapsedMilliseconds, Exception? exception)
    {
        if (exception is not null)
        {
            return LogEventLevel.Error;
        }

        if (context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase))
        {
            return LogEventLevel.Verbose;
        }

        return context.Response.StatusCode >= StatusCodes.Status500InternalServerError
            ? LogEventLevel.Error
            : LogEventLevel.Information;
    }
}
