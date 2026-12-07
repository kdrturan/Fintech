using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Messaging.Outbox;

/// <summary>Runs one module's <see cref="OutboxRelay{TContext}"/> for the lifetime of the application.</summary>
internal sealed class OutboxRelayService<TContext>(
    IServiceScopeFactory scopes,
    MessagingMetrics metrics,
    IOptions<OutboxRelayOptions> options,
    TimeProvider time,
    ILogger<OutboxRelayService<TContext>> logger) : BackgroundService
    where TContext : DbContext
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.Value.Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                int published;
                do
                {
                    // A scope per round, so each round gets a fresh DbContext. The broker channel is the publisher's and outlives it.
                    await using var scope = scopes.CreateAsyncScope();
                    published = await scope.ServiceProvider.GetRequiredService<OutboxRelay<TContext>>().RunOnceAsync(stoppingToken);
                }
                while (published == options.Value.BatchSize);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The broker may be down. The messages stay in the outbox and the next tick tries again.
                OutboxLog.RoundFailed(logger, typeof(TContext).Name, exception);
            }

            // After every round, failed ones too: those are when it matters.
            await MeasureAsync(stoppingToken);
        }
    }

    private async Task MeasureAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var relay = scope.ServiceProvider.GetRequiredService<OutboxRelay<TContext>>();
            metrics.OutboxWaiting(relay.Module, await relay.OldestWaitingAsync(stoppingToken));
            metrics.OutboxSetAside(relay.Module, await relay.SetAsideAsync(stoppingToken));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The database may be down. The last measurement stays, and the age it shows keeps growing.
            OutboxLog.MeasureFailed(logger, typeof(TContext).Name, exception);
        }
    }
}

internal static partial class OutboxLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "An outbox relay round for {Context} failed.")]
    public static partial void RoundFailed(ILogger logger, string context, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Measuring the outbox of {Context} failed.")]
    public static partial void MeasureFailed(ILogger logger, string context, Exception exception);
}
