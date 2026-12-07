using System.Text.RegularExpressions;
using Npgsql;

namespace Banking.Messaging.Operations;

/// <summary>
/// Gives outbox messages the broker refused back to the relay, with their attempts counted from zero, once whatever
/// made the broker refuse them is fixed: the ones set aside (<see cref="Outbox.OutboxMessage.FailedAt"/>) and the ones
/// still waiting for their next attempt, which go out on the next round instead of after their wait.
/// </summary>
public static partial class OutboxRelease
{
    /// <param name="connectionString">The bank's database; the application role may do this.</param>
    /// <param name="module">The module whose outbox it is, by its schema: <c>ledger</c>, <c>identity</c>, <c>transfers</c>.</param>
    /// <param name="messageId">Only this message; every refused message of the module when null.</param>
    /// <param name="cancellationToken">Cancels the release.</param>
    /// <returns>How many messages went back to the relay.</returns>
    public static async Task<int> ReleaseAsync(string connectionString, string module, Guid? messageId, CancellationToken cancellationToken)
    {
        // The schema becomes part of the SQL, so it is checked against what a schema name may be: nothing else gets in.
        if (!SchemaName().IsMatch(module))
        {
            throw new ArgumentException($"'{module}' is not a module: use its schema name, such as ledger.", nameof(module));
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"UPDATE \"{module}\".outbox SET attempts = 0, last_error = NULL, next_attempt_at = NULL, failed_at = NULL "
            + "WHERE attempts > 0 AND published_at IS NULL AND (@id IS NULL OR id = @id)",
            connection);
        command.Parameters.Add(new NpgsqlParameter<Guid?>("id", messageId));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [GeneratedRegex("^[a-z_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SchemaName();
}
