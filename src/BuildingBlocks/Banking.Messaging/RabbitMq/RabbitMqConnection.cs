using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Banking.Messaging.RabbitMq;

/// <summary>
/// One of the application's two connections to the broker, one for publishing and one for consuming; channels are
/// cheap, connections are not. Kept apart because the broker slows down or blocks a connection that publishes too
/// fast (flow control), and a consumer on the same connection could then not acknowledge what it has handled.
/// Opened when first needed, not at startup, so the API starts and serves requests while the broker is down.
/// </summary>
public sealed class RabbitMqConnection(IOptions<RabbitMqOptions> options, string purpose) : IAsyncDisposable
{
    /// <summary>The service key of the connection the outbox relays publish on.</summary>
    public const string Publishing = "publishing";

    /// <summary>The service key of the connection the consumers receive on.</summary>
    public const string Consuming = "consuming";

    private readonly SemaphoreSlim _gate = new(1, 1);

    private IConnection? _connection;

    public async Task<IConnection> GetAsync(CancellationToken cancellationToken)
    {
        if (_connection is { IsOpen: true } open)
        {
            return open;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_connection is { IsOpen: true } current)
            {
                return current;
            }

            if (_connection is not null)
            {
                await _connection.DisposeAsync();
            }

            // No automatic recovery: a closed connection is simply replaced the next time it is asked for. The relay
            // runs in rounds, so the next round is the retry; a consumer's subscription loop subscribes again.
            var factory = new ConnectionFactory
            {
                Uri = new Uri(options.Value.ConnectionString),
                AutomaticRecoveryEnabled = false,
                ClientProvidedName = $"banking-api.{purpose}",
            };

            _connection = await factory.CreateConnectionAsync(cancellationToken);
            return _connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        _gate.Dispose();
    }
}
