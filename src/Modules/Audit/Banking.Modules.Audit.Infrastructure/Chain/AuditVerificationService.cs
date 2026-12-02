using Banking.Modules.Audit.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Audit.Infrastructure.Chain;

/// <summary>Runs <see cref="AuditChainVerifier"/> when the application starts and then on a fixed interval.</summary>
internal sealed partial class AuditVerificationService(
    IServiceScopeFactory scopes,
    AuditMetrics metrics,
    IOptions<AuditVerificationOptions> options,
    TimeProvider time,
    ILogger<AuditVerificationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.Value.Interval, time);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var report = await scope.ServiceProvider.GetRequiredService<AuditChainVerifier>().VerifyAsync(stoppingToken);
                metrics.Verified(report);
                if (!report.IsIntact)
                {
                    LogBroken(report.BrokenAt!.Value, report.Problem!.Value, report.Verified);
                }
                else
                {
                    // The last hash goes to the logs, outside the database: what to compare with if records go missing
                    // from the end of the chain.
                    LogIntact(report.Verified, report.LastPosition, report.LastHashHex);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One failed run must not stop the job; the next one reads the chain again. Until then nobody knows.
                metrics.NotVerified();
                LogRunFailed(exception);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Audit chain intact: {Verified} record(s), the last at position {Position} with hash {Hash}.")]
    private partial void LogIntact(int verified, long? position, string hash);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Audit chain broken at position {Position}: {Problem}. {Verified} record(s) before it are intact.")]
    private partial void LogBroken(long position, AuditLink problem, int verified);

    [LoggerMessage(Level = LogLevel.Error, Message = "An audit chain verification run failed.")]
    private partial void LogRunFailed(Exception exception);
}
