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
          dotnet run --project tools/Banking.Ops -- notifications release [--notification <id>]
              Gives notifications that could not be sent back to the delivery, all of them or one.
          dotnet run --project tools/Banking.Ops -- database migrate <bank|notifications>
              Applies the database's pending migrations. Before the new version of the applications starts.

        Settings come from the environment, under the names the applications read:
          ConnectionStrings__RabbitMq   for dead-letters, such as amqp://user:password@localhost:5672/
          RabbitMq__Exchange            for dead-letters, such as banking.events
          ConnectionStrings__Banking    for outbox, the bank's database
          ConnectionStrings__Notifications
                                        for notifications, the Notifications service's database
        For database migrate the connection string is the owner's: banking_owner or notifications_owner.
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

            case ["notifications", "release", .. var rest] when TryId(rest, "--notification", out var notificationId):
                {
                    if (Missing(setting, output, "ConnectionStrings__Notifications", out var database))
                    {
                        return 2;
                    }

                    var released = await NotificationRelease.ReleaseAsync(database, notificationId, cancellationToken);
                    await output.WriteLineAsync($"{released} notification(s) given back to the delivery.");
                    return 0;
                }

            case ["database", "migrate", "bank" or "notifications"]:
                {
                    var bank = args[2] == "bank";
                    if (Missing(setting, output, bank ? "ConnectionStrings__Banking" : "ConnectionStrings__Notifications", out var owner))
                    {
                        return 2;
                    }

                    await (bank ? DatabaseMigration.MigrateBankAsync(owner, cancellationToken) : DatabaseMigration.MigrateNotificationsAsync(owner, cancellationToken));
                    await output.WriteLineAsync($"The {args[2]} database is up to date.");
                    return 0;
                }

            default:
                await output.WriteLineAsync(Usage);
                return 2;
        }
    }

    private static bool TryMessage(string[] rest, out Guid? messageId) => TryId(rest, "--message", out messageId);

    /// <summary>Nothing more on the command line, or the option and an id.</summary>
    private static bool TryId(string[] rest, string option, out Guid? id)
    {
        id = null;
        switch (rest)
        {
            case []:
                return true;
            case [var name, var text] when name == option && Guid.TryParse(text, out var parsed):
                id = parsed;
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
