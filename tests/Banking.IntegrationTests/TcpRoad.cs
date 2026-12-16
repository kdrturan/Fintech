using System.Net;
using System.Net.Sockets;

namespace Banking.IntegrationTests;

/// <summary>
/// A port that refuses connections until the test opens it, and from then on leads to the real server: an outage that
/// ends, which a container shared by every test cannot have.
/// </summary>
public sealed class TcpRoad(string host, int port) : IDisposable
{
    private readonly CancellationTokenSource _closing = new();
    private TcpListener? _listener;

    public int Port { get; } = FreePort();

    public void Open()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _ = AcceptAsync(_listener);
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        try
        {
            while (true)
            {
                _ = CarryAsync(await listener.AcceptTcpClientAsync(_closing.Token));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException)
        {
            // The test is over.
        }
    }

    private async Task CarryAsync(TcpClient caller)
    {
        try
        {
            using (caller)
            using (var server = new TcpClient())
            {
                await server.ConnectAsync(host, port, _closing.Token);
                await Task.WhenAny(
                    caller.GetStream().CopyToAsync(server.GetStream(), _closing.Token),
                    server.GetStream().CopyToAsync(caller.GetStream(), _closing.Token));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or IOException)
        {
            // One side hung up.
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        _closing.Cancel();
        _listener?.Dispose();
        _closing.Dispose();
    }
}
