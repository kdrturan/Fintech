using System.Text;
using Banking.Messaging.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Banking.Messaging.RabbitMq;

/// <summary>
/// Publishes one relay's messages with publisher confirms: <see cref="PublishAsync"/> returns only when the broker has
/// stored the message. One per relay for the life of the application, with one channel that stays open across rounds.
/// The relay runs one round at a time, so the channel has a single user and needs no lock.
/// </summary>
internal sealed class RabbitMqOutboxPublisher<TContext>(
    [FromKeyedServices(RabbitMqConnection.Publishing)] RabbitMqConnection connection,
    IOptions<RabbitMqOptions> options)
    : IOutboxPublisher<TContext>, IAsyncDisposable
    where TContext : DbContext
{
    // Tracking on: the library waits for each message's confirmation and throws if the broker nacks or returns it.
    private static readonly CreateChannelOptions Confirmed = new(
        publisherConfirmationsEnabled: true,
        publisherConfirmationTrackingEnabled: true);

    private IChannel? _channel;

    public async Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        var channel = await GetChannelAsync(cancellationToken);

        // The span lives until the broker has confirmed, so it measures the publishing; the consumer continues from it.
        using var activity = MessagingTelemetry.StartPublish(message, options.Value.Exchange);
        var headers = new Dictionary<string, object?> { [RabbitMqTopology.OccurredAtHeader] = message.OccurredAt.ToUnixTimeMilliseconds() };
        if (activity is not null)
        {
            headers[MessagingTelemetry.TraceParentHeader] = activity.Id;
        }

        var properties = new BasicProperties
        {
            // Consumers recognise a message they have already handled by this id.
            MessageId = message.Id.ToString(),
            Type = message.Type,
            ContentType = "application/json",

            // Written to disk by the broker, so a broker restart does not lose it.
            Persistent = true,
            Timestamp = new AmqpTimestamp(message.OccurredAt.ToUnixTimeSeconds()),
            Headers = headers,
        };

        // Mandatory: a message that reaches no queue is returned as an error instead of vanishing. The alternate exchange
        // (RabbitMqTopology) normally catches it first.
        try
        {
            await channel.BasicPublishAsync(
                options.Value.Exchange,
                routingKey: message.Type,
                mandatory: true,
                basicProperties: properties,
                body: Encoding.UTF8.GetBytes(message.Payload),
                cancellationToken: cancellationToken);
        }
        catch (PublishException exception)
        {
            // The broker was there and said no: a nack, or the message came back because no queue took it.
            MessagingTelemetry.Failed(activity, exception);
            throw new MessageRefusedException(
                exception.IsReturn ? "The broker returned the message: no queue took it." : "The broker refused the message (nack).",
                exception);
        }
        catch (Exception exception)
        {
            MessagingTelemetry.Failed(activity, exception);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync();
        }
    }

    /// <summary>
    /// The channel of earlier rounds while it is open. The broker closes a channel for good on a channel error (an
    /// exchange that is gone, a declaration that does not match), and a lost connection takes its channels with it; the
    /// next message then gets a new channel, which declares the topology again. A nack or a returned message leaves the
    /// channel open and usable.
    /// </summary>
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
        var channel = await opened.CreateChannelAsync(Confirmed, cancellationToken);
        try
        {
            await RabbitMqTopology.DeclareAsync(channel, options.Value.Exchange, cancellationToken);
        }
        catch
        {
            // A declaration the broker refuses closes the new channel; do not keep it.
            await channel.DisposeAsync();
            throw;
        }

        _channel = channel;
        return channel;
    }
}
