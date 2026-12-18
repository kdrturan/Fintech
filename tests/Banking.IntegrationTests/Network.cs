using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Banking.IntegrationTests;

/// <summary>For tests whose hosts talk over real sockets: a host that listens on a port, and an address where nobody does.</summary>
internal static class Network
{
    public static WebApplicationFactory<T> Started<T>(WebApplicationFactory<T> host)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(host);
        host.UseKestrel(0);
        host.StartServer();
        return host;
    }

    /// <summary>An address nobody listens on: a connection to it is refused at once.</summary>
    public static string Unused() => $"http://127.0.0.1:{UnusedPort()}/";

    public static int UnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

/// <summary>
/// The line between the Notifications service and the bank, which a test can pull out and plug back in while the
/// service runs. Pulled out, every request goes to a port nobody listens on: refused over a real socket, as when the
/// bank is down. Plugged in, the same request reaches the bank.
/// </summary>
internal sealed class Cable
{
    private readonly int _deadPort = Network.UnusedPort();

    public bool PluggedIn { get; set; } = true;

    public HttpMessageHandler CreateHandler() => new Plug(this);

    private sealed class Plug(Cable cable) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!cable.PluggedIn)
            {
                request.RequestUri = new UriBuilder(request.RequestUri!) { Host = "127.0.0.1", Port = cable._deadPort }.Uri;
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
