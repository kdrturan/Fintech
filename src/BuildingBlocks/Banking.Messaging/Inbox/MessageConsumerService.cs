using Banking.Messaging.RabbitMq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Messaging.Inbox;

/// <summary>
/// Keeps one module's consumer subscribed for the lifetime of the application. When the broker or the connection goes
/// away, it waits <see cref="MessageConsumerOptions.RetryInterval"/> and subscribes again; messages wait in the queue
/// meanwhile, and the ones handed out but not yet acknowledged come back.
/// </summary>
internal sealed class MessageConsumerService<TContext>(
    RabbitMqConsumer<TContext> consumer,
    IOptions<MessageConsumerOptions> options,
    TimeProvider time,
    ILogger<MessageConsumerService<TContext>> logger) : BackgroundService
    where TContext : DbContext
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        try
        {
            while (true)
            {
                try
                {
                    await consumer.RunAsync(stoppingToken);
                    ConsumerLog.SubscriptionLost(logger, consumer.Queue);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    ConsumerLog.SubscribeFailed(logger, consumer.Queue, exception);
                }

                await Task.Delay(options.Value.RetryInterval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The application is stopping.
        }
    }
}
