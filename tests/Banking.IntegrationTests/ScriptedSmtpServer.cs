using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Banking.IntegrationTests;

/// <summary>
/// A mail server that misbehaves as told, for what a healthy Mailpit never does: staying silent, hanging up, closing
/// down. It answers each command with whatever <paramref name="answer"/> returns for it.
/// </summary>
/// <param name="answer">The command line, or an empty one for the greeting, to the answer: a line, <see cref="Silence"/> or <see cref="HangUp"/>.</param>
internal sealed class ScriptedSmtpServer(Func<string, string> answer) : IAsyncDisposable
{
    public const string Silence = "silence";

    public const string HangUp = "hang up";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopped = new();
    private Task _accepting = Task.CompletedTask;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Every command received, over all connections.</summary>
    public ConcurrentQueue<string> Commands { get; } = new();

    /// <summary>The usual answers of a server that takes everything, for scripts that change only one of them.</summary>
    public static string Healthy(string command) => command switch
    {
        "" => "220 ready",
        "DATA" => "354 go ahead",
        "QUIT" => "221 bye",
        _ => "250 ok",
    };

    public ScriptedSmtpServer Start()
    {
        _listener.Start();
        _accepting = AcceptAsync();
        return this;
    }

    public async ValueTask DisposeAsync()
    {
        await _stopped.CancelAsync();
        _listener.Stop();
        await _accepting;
        _listener.Dispose();
        _stopped.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                // One conversation at a time is all the tests need.
                using var client = await _listener.AcceptTcpClientAsync(_stopped.Token);
                await TalkAsync(client);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    private async Task TalkAsync(TcpClient client)
    {
        try
        {
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var command = string.Empty;
            var inText = false;
            while (true)
            {
                var reply = inText && command != "." ? null : answer(command);
                if (reply == HangUp)
                {
                    return;
                }

                if (reply is not null && reply != Silence)
                {
                    inText = reply.StartsWith("354", StringComparison.Ordinal);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reply + "\r\n"), _stopped.Token);
                }

                if (await reader.ReadLineAsync(_stopped.Token) is not { } line)
                {
                    return;
                }

                command = line;
                if (!inText)
                {
                    Commands.Enqueue(line);
                }
            }
        }
        catch (IOException)
        {
            // The other side hung up.
        }
    }
}
