using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Modules.Notifications.Infrastructure.Delivery;

/// <summary>Runs <see cref="NotificationDelivery"/> for the lifetime of the application.</summary>
internal sealed partial class NotificationDeliveryService(
    IServiceScopeFactory scopes,
    NotificationMetrics metrics,
    IOptions<NotificationDeliveryOptions> options,
    TimeProvider time,
    ILogger<NotificationDeliveryService> logger) : BackgroundService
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
                int taken;
                do
                {
                    // A scope per round: a fresh DbContext, and a connection to the mail server that ends with the round.
                    await using var scope = scopes.CreateAsyncScope();
                    taken = await scope.ServiceProvider.GetRequiredService<NotificationDelivery>().RunOnceAsync(stoppingToken);
                }
                while (taken == options.Value.BatchSize);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The mail server or the database may be down. The notifications stay stored and the next tick tries again.
                LogRoundFailed(exception);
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
            var delivery = scope.ServiceProvider.GetRequiredService<NotificationDelivery>();
            metrics.Waiting(await delivery.OldestWaitingAsync(stoppingToken), await delivery.SetAsideAsync(stoppingToken));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The last measurement stays, and the age it shows keeps growing.
            LogMeasureFailed(exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A notification delivery round failed.")]
    private partial void LogRoundFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Measuring the waiting notifications failed.")]
    private partial void LogMeasureFailed(Exception exception);
}
