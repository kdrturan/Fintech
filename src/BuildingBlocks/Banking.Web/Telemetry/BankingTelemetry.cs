using System.Diagnostics;
using Banking.Web.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Banking.Web.Telemetry;

/// <summary>
/// Traces and metrics with the OpenTelemetry SDK. Logs are not here: Serilog sends them (<see cref="BankingLogging"/>),
/// to the same place, under the same service name, and every log event carries the trace id of the span it was written in.
/// <list type="bullet">
/// <item>Traces: every request, every database command and call to another service made for one, and our own spans (the messaging's).</item>
/// <item>Metrics: what ASP.NET Core, the runtime and Npgsql measure already, and our own (transfers, outbox, consumers, audit).</item>
/// <item>Exported over OTLP when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set, as the logs are.</item>
/// </list>
/// </summary>
public static class BankingTelemetry
{
    /// <summary>The name Npgsql gives its traces and its metrics; it records both itself, without a package.</summary>
    public const string NpgsqlSource = "Npgsql";

    /// <summary>The runtime's own metrics (GC, threads, exceptions), built into .NET 9 and later.</summary>
    public const string RuntimeMeter = "System.Runtime";

    /// <summary>
    /// Calls to other services, recorded by .NET itself. The span is the parent of the other service's own: without it a
    /// trace through the gateway would have a hole between the two processes.
    /// </summary>
    public const string HttpClientSource = "System.Net.Http";

    /// <summary>
    /// Every activity source and meter of ours: Banking.Messaging, Banking.Transfers, Banking.Audit, and whatever a new
    /// module adds under the same prefix. One wildcard, so this project need not know the modules.
    /// </summary>
    public const string OwnSources = "Banking.*";

    /// <param name="builder">The application's builder.</param>
    /// <param name="serviceName">What this process is called wherever its telemetry arrives; the same as in <c>AddBankingLogging</c>.</param>
    public static IHostApplicationBuilder AddBankingTelemetry(this IHostApplicationBuilder builder, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName, serviceInstanceId: BankingLogging.ServiceInstanceId)
                .AddAttributes([new("deployment.environment.name", builder.Environment.EnvironmentName)]))
            .WithTracing(tracing => tracing
                .SetSampler(new ParentBasedSampler(new KeepWorkNotLoneCommands()))
                .AddAspNetCoreInstrumentation(options => options.Filter = context => !IsHealthProbe(context))
                .AddSource(NpgsqlSource)
                .AddSource(HttpClientSource)
                .AddSource(OwnSources))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddMeter(RuntimeMeter, NpgsqlSource, OwnSources));

        // The exporter reads the endpoint, the protocol and the headers from the same OTEL_* settings as Serilog's sink.
        if (!string.IsNullOrWhiteSpace(builder.Configuration[BankingLogging.OtlpEndpointKey]))
        {
            telemetry.UseOtlpExporter();
        }

        return builder;
    }

    /// <summary>
    /// Probes come every few seconds and say nothing new; their database check would follow them into the trace too,
    /// since a span whose parent is not recorded is not recorded either.
    /// </summary>
    internal static bool IsHealthProbe(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Decides for a span that starts a trace, one with no parent. A request, a message published or handled starts a
    /// trace worth keeping. A database command on its own does not: the outbox relays and the recovery job ask the
    /// database every second, and each question would be a trace of its own, burying the ones that matter. A command
    /// made for a request or a message has a parent, and the parent decides.
    /// </summary>
    internal sealed class KeepWorkNotLoneCommands : Sampler
    {
        private static readonly SamplingResult Keep = new(SamplingDecision.RecordAndSample);
        private static readonly SamplingResult Drop = new(SamplingDecision.Drop);

        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters) =>
            samplingParameters.Kind == ActivityKind.Client ? Drop : Keep;
    }
}
