using System.Globalization;
using System.Text;
using Banking.Messaging.Inbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Banking.Messaging.RabbitMq;

/// <summary>
/// One module's consumer on the broker: its queue, its channel, and what happens to each delivery. A message is
/// acknowledged only after its transaction committed; a failure sends it back after a wait, and the queue dead-letters
/// it after <see cref="RabbitMqTopology.MaxDeliveries"/> deliveries.
/// </summary>
/// <typeparam name="TContext">The module context the consumer belongs to.</typeparam>
public sealed class RabbitMqConsumer<TContext>(
    [FromKeyedServices(RabbitMqConnection.Consuming)] RabbitMqConnection connection,
    IServiceScopeFactory scopes,
    ConsumerSettings<TContext> consumer,
    MessagingMetrics metrics,
    IOptions<RabbitMqOptions> rabbit,
    IOptions<MessageConsumerOptions> options,
    TimeProvider time,
    ILogger<RabbitMqConsumer<TContext>> logger) : IAsyncDisposable
    where TContext : DbContext
{
    private IChannel? _channel;

    /// <summary>The consumer's queue on the broker, such as <c>banking.events.notifications</c>.</summary>
    public string Queue => RabbitMqTopology.QueueName(rabbit.Value.Exchange, consumer.Name);

    /// <summary>
    /// Declares the consumer's queues, so that from now on every matching message is kept for it. The subscription does
    /// this when the application starts; tests, which have no subscription, do it before publishing.
    /// </summary>
    public Task DeclareAsync(CancellationToken cancellationToken) => GetChannelAsync(cancellationToken);

    /// <summary>Takes one waiting message, if there is one, and handles it as the subscription would. Only tests use it.</summary>
    /// <returns>False if the queue was empty.</returns>
    public async Task<bool> ConsumeOnceAsync(CancellationToken cancellationToken)
    {
        var channel = await GetChannelAsync(cancellationToken);
        var message = await channel.BasicGetAsync(Queue, autoAck: false, cancellationToken);
        if (message is null)
        {
            return false;
        }

        await DeliverAsync(channel, message.DeliveryTag, message.BasicProperties, message.Body, cancellationToken);
        return true;
    }

    /// <summary>Subscribes and handles messages as they arrive, one at a time, until the channel closes or the application stops.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var channel = await GetChannelAsync(cancellationToken);

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += (_, _) =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };

        var subscription = new AsyncEventingBasicConsumer(channel);
        subscription.ReceivedAsync += (_, delivery) =>
            DeliverAsync(channel, delivery.DeliveryTag, delivery.BasicProperties, delivery.Body, cancellationToken);

        await channel.BasicConsumeAsync(Queue, autoAck: false, subscription, cancellationToken);
        if (!channel.IsOpen)
        {
            return;
        }

        await closed.Task.WaitAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync();
        }
    }

    private async Task DeliverAsync(
        IChannel channel,
        ulong deliveryTag,
        IReadOnlyBasicProperties properties,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken)
    {
        // Everything below, the inbox and the handler's database work included, is part of the publisher's trace.
        using var activity = MessagingTelemetry.StartProcess(properties, Queue);

        // Without an id a second delivery could not be told apart from the first: never handle such a message.
        if (!Guid.TryParse(properties.MessageId, out var id))
        {
            MessagingTelemetry.Failed(activity, "missing message id");
            ConsumerLog.Unreadable(logger, Queue, properties.MessageId, properties.Type, exception: null);
            await channel.BasicRejectAsync(deliveryTag, requeue: false, cancellationToken);
            metrics.DeadLetteredMessage(consumer.Name, MessagingMetrics.MissingMessageId);
            return;
        }

        var message = new IncomingMessage(id, properties.Type ?? string.Empty, Encoding.UTF8.GetString(body.Span), OccurredAt(properties));
        try
        {
            bool handled;
            await using (var scope = scopes.CreateAsyncScope())
            {
                handled = await scope.ServiceProvider.GetRequiredService<InboxProcessor<TContext>>().ProcessAsync(message, cancellationToken);
            }

            // Only now, after the commit. Had the process died before this line, the broker would deliver the message
            // again, and the inbox would recognise it.
            await channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken);

            if (!handled)
            {
                ConsumerLog.Duplicate(logger, Queue, message.Id, message.Type);
            }
        }
        catch (UnreadableMessageException exception)
        {
            MessagingTelemetry.Failed(activity, exception);

            // Rejected without requeue: the queue dead-letters it at once instead of handing it out again.
            ConsumerLog.Unreadable(logger, Queue, properties.MessageId, message.Type, exception);
            await channel.BasicRejectAsync(deliveryTag, requeue: false, cancellationToken);
            metrics.DeadLetteredMessage(consumer.Name, exception.GetType().Name);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            MessagingTelemetry.Failed(activity, exception);
            ConsumerLog.HandlingFailed(logger, Queue, message.Id, message.Type, exception);

            // Back to the queue, to be tried again, but not at once: retried within milliseconds, five tries would be
            // used up before a restarting database is back.
            var returns = DeliveryCount(properties);
            var last = returns + 1 >= RabbitMqTopology.MaxDeliveries;
            if (!last)
            {
                await Task.Delay(options.Value.RetryDelay * Math.Pow(2, returns), time, cancellationToken);
            }

            // Reject, not nack: RabbitMQ 4 counts a reject with requeue towards the delivery limit, a nack with requeue
            // not at all (measured), and the message would come back forever. After the limit the queue dead-letters it.
            await channel.BasicRejectAsync(deliveryTag, requeue: true, cancellationToken);
            if (last)
            {
                metrics.DeadLetteredMessage(consumer.Name, MessagingMetrics.DeliveryLimit);
            }
        }
    }

    /// <summary>How often the quorum queue has had the message back; the header is missing on the first delivery.</summary>
    private static long DeliveryCount(IReadOnlyBasicProperties properties) =>
        properties.Headers?.TryGetValue("x-delivery-count", out var count) == true && count is not null
            ? Convert.ToInt64(count, CultureInfo.InvariantCulture)
            : 0;

    /// <summary>When the event happened, as its outbox recorded it; null if the publisher did not say.</summary>
    private static DateTimeOffset? OccurredAt(IReadOnlyBasicProperties properties) =>
        properties.Headers?.TryGetValue(RabbitMqTopology.OccurredAtHeader, out var value) == true && value is long milliseconds
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : null;

    /// <summary>The channel of earlier deliveries while it is open, as for the publisher; a new one declares the queues again.</summary>
    private async Task<IChannel> GetChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true } open)
        {
            return open;
        }

        if (_channel is not null)
        {
            await _channel.DisposeAsync();
            _channel = null;
        }

        var opened = await connection.GetAsync(cancellationToken);
        var channel = await opened.CreateChannelAsync(cancellationToken: cancellationToken);
        try
        {
            await RabbitMqTopology.DeclareConsumerAsync(channel, rabbit.Value.Exchange, consumer.Name, consumer.Bindings, options.Value.DeadLetterRetention, cancellationToken);
            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: (ushort)options.Value.Prefetch, global: false, cancellationToken);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }

        _channel = channel;
        return channel;
    }
}
