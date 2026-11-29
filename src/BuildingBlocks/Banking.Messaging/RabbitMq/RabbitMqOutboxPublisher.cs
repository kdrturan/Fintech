using System.Text;
using Banking.Messaging.Outbox;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Banking.Messaging.RabbitMq;

/// <summary>
/// Publishes with publisher confirms: <see cref="PublishAsync"/> returns only when the broker has stored the message.
/// One channel per scope, so one per relay round; the scope disposes it.
/// </summary>
internal sealed class RabbitMqOutboxPublisher(RabbitMqConnection connection, IOptions<RabbitMqOptions> options)
    : IOutboxPublisher, IAsyncDisposable
{
    // Tracking on: the library waits for each message's confirmation and throws if the broker nacks or returns it.
    private static readonly CreateChannelOptions Confirmed = new(
        publisherConfirmationsEnabled: true,
        publisherConfirmationTrackingEnabled: true);

    private IChannel? _channel;

    public async Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        var channel = _channel ??= await OpenAsync(cancellationToken);
        var properties = new BasicProperties
        {
            // Consumers recognise a message they have already handled by this id.
            MessageId = message.Id.ToString(),
            Type = message.Type,
            ContentType = "application/json",

            // Written to disk by the broker, so a broker restart does not lose it.
            Persistent = true,
            Timestamp = new AmqpTimestamp(message.OccurredAt.ToUnixTimeSeconds()),
        };

        // Mandatory: a message that reaches no queue is returned as an error instead of vanishing. The alternate exchange
        // (RabbitMqTopology) normally catches it first.
        await channel.BasicPublishAsync(
            options.Value.Exchange,
            routingKey: message.Type,
            mandatory: true,
            basicProperties: properties,
            body: Encoding.UTF8.GetBytes(message.Payload),
            cancellationToken: cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync();
        }
    }

    private async Task<IChannel> OpenAsync(CancellationToken cancellationToken)
    {
        var open = await connection.GetAsync(cancellationToken);
        var channel = await open.CreateChannelAsync(Confirmed, cancellationToken);
        await RabbitMqTopology.DeclareAsync(channel, options.Value.Exchange, cancellationToken);
        return channel;
    }
}
