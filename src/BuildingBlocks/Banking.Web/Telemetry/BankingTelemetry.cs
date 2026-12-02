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
/// <item>Traces: every request, every database command made for one, and the messaging spans passed in as sources.</item>
/// <item>Metrics: what ASP.NET Core, the runtime and Npgsql measure already.</item>
/// <item>Exported over OTLP when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set, as the logs are.</item>
/// </list>
/// </summary>
public static class BankingTelemetry
{
    /// <summary>The name Npgsql gives its traces and its metrics; it records both itself, without a package.</summary>
    public const string NpgsqlSource = "Npgsql";

    /// <summary>The runtime's own metrics (GC, threads, exceptions), built into .NET 9 and later.</summary>
    public const string RuntimeMeter = "System.Runtime";

    /// <param name="builder">The application's builder.</param>
    /// <param name="sources">Further activity sources to record, such as the messaging's.</param>
    public static IHostApplicationBuilder AddBankingTelemetry(this IHostApplicationBuilder builder, params string[] sources)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var telemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(BankingLogging.ServiceName, serviceInstanceId: BankingLogging.ServiceInstanceId)
                .AddAttributes([new("deployment.environment.name", builder.Environment.EnvironmentName)]))
            .WithTracing(tracing => tracing
                .SetSampler(new ParentBasedSampler(new KeepWorkNotLoneCommands()))
                .AddAspNetCoreInstrumentation(options => options.Filter = context => !IsHealthProbe(context))
                .AddSource(NpgsqlSource)
                .AddSource(sources))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddMeter(RuntimeMeter, NpgsqlSource));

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
