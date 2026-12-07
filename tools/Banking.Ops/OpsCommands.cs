using Banking.Messaging.Operations;
using RabbitMQ.Client;

namespace Banking.Ops;

/// <summary>The commands, apart from the console, so tests can run them with settings of their own.</summary>
public static class OpsCommands
{
    public const string Usage = """
        Usage:
          dotnet run --project tools/Banking.Ops -- dead-letters replay <consumer> [--message <id>]
              Sends a consumer's dead letters back to its queue, all of them or one.
          dotnet run --project tools/Banking.Ops -- outbox release <module> [--message <id>]
              Gives outbox messages the broker refused back to the relay, all of the module's or one.

        Settings come from the environment, under the names the API reads:
          ConnectionStrings__RabbitMq   for dead-letters, such as amqp://user:password@localhost:5672/
          RabbitMq__Exchange            for dead-letters, such as banking.events
          ConnectionStrings__Banking    for outbox
        """;

    /// <param name="args">The command line.</param>
    /// <param name="setting">Reads a setting by its environment variable name.</param>
    /// <param name="output">Where the result is written.</param>
    /// <param name="cancellationToken">Ctrl+C.</param>
    /// <returns>0 when done, 2 when the command or a setting is wrong.</returns>
    public static async Task<int> RunAsync(string[] args, Func<string, string?> setting, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(setting);
        ArgumentNullException.ThrowIfNull(output);

        switch (args)
        {
            case ["dead-letters", "replay", var consumer, .. var rest] when TryMessage(rest, out var messageId):
                {
                    if (Missing(setting, output, "ConnectionStrings__RabbitMq", out var broker) || Missing(setting, output, "RabbitMq__Exchange", out var exchange))
                    {
                        return 2;
                    }

                    await using var connection = await new ConnectionFactory { Uri = new Uri(broker) }.CreateConnectionAsync(cancellationToken);
                    var replayed = await DeadLetterReplay.ReplayAsync(connection, exchange, consumer, messageId, cancellationToken);
                    await output.WriteLineAsync($"{replayed} dead letter(s) of {consumer} sent back to its queue.");
                    return 0;
                }

            case ["outbox", "release", var module, .. var rest] when TryMessage(rest, out var messageId):
                {
                    if (Missing(setting, output, "ConnectionStrings__Banking", out var database))
                    {
                        return 2;
                    }

                    var released = await OutboxRelease.ReleaseAsync(database, module, messageId, cancellationToken);
                    await output.WriteLineAsync($"{released} message(s) of {module}.outbox given back to the relay.");
                    return 0;
                }

            default:
                await output.WriteLineAsync(Usage);
                return 2;
        }
    }

    /// <summary>Nothing after the name, or <c>--message</c> and a message id.</summary>
    private static bool TryMessage(string[] rest, out Guid? messageId)
    {
        messageId = null;
        switch (rest)
        {
            case []:
                return true;
            case ["--message", var text] when Guid.TryParse(text, out var id):
                messageId = id;
                return true;
            default:
                return false;
        }
    }

    private static bool Missing(Func<string, string?> setting, TextWriter output, string name, out string value)
    {
        value = setting(name) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        output.WriteLine($"Set {name}.");
        return true;
    }
}
