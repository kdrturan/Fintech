using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Banking.Web.RateLimiting;

/// <summary>
/// The one connection to Valkey for the life of the application, opened on first use: the application starts, and keeps
/// serving what does not need limits, while Valkey is down. The client reconnects by itself.
/// </summary>
public sealed class ValkeyConnection(IOptions<RateLimitOptions> options) : IAsyncDisposable
{
    private readonly SemaphoreSlim _opening = new(1, 1);
    private ConnectionMultiplexer? _connection;

    public async Task<IDatabase> GetDatabaseAsync(CancellationToken cancellationToken)
    {
        if (_connection is { } opened)
        {
            return opened.GetDatabase();
        }

        await _opening.WaitAsync(cancellationToken);
        try
        {
            _connection ??= await ConnectionMultiplexer.ConnectAsync(Configuration(options.Value.ConnectionString));
            return _connection.GetDatabase();
        }
        finally
        {
            _opening.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        _opening.Dispose();
    }

    private static ConfigurationOptions Configuration(string connectionString)
    {
        var configuration = ConfigurationOptions.Parse(connectionString);

        // Connect even if Valkey is not there yet, and keep trying in the background.
        configuration.AbortOnConnectFail = false;

        // While disconnected, fail a command at once instead of holding it until a timeout: a limit that cannot be
        // checked is decided by its policy (open or closed) right away, not after the client has waited for seconds.
        configuration.BacklogPolicy = BacklogPolicy.FailFast;
        configuration.ConnectTimeout = 2000;
        configuration.AsyncTimeout = 1000;
        return configuration;
    }
}
