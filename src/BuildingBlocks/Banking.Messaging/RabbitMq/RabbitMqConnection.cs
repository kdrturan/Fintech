using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Banking.Messaging.RabbitMq;

/// <summary>
/// The application's one connection to the broker; channels are cheap, connections are not. Opened when first needed,
/// not at startup, so the API starts and serves requests while the broker is down: messages wait in the outbox.
/// </summary>
public sealed class RabbitMqConnection(IOptions<RabbitMqOptions> options) : IAsyncDisposable
{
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
            // runs in rounds, so the next round is the retry.
            var factory = new ConnectionFactory
            {
                Uri = new Uri(options.Value.ConnectionString),
                AutomaticRecoveryEnabled = false,
                ClientProvidedName = "banking-api",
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
