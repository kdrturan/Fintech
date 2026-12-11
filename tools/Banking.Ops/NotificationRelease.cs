using Npgsql;

namespace Banking.Ops;

/// <summary>
/// Gives notifications that could not be sent back to the delivery, with their attempts counted from zero, once the
/// cause is fixed: the ones set aside, and the ones still waiting for their next attempt.
/// </summary>
public static class NotificationRelease
{
    /// <param name="connectionString">The database the notifications are in; the application role may do this.</param>
    /// <param name="notificationId">Only this one; every notification that failed when null.</param>
    /// <param name="cancellationToken">Cancels the release.</param>
    /// <returns>How many notifications went back to the delivery.</returns>
    public static async Task<int> ReleaseAsync(string connectionString, Guid? notificationId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE notifications.notifications "
            + "SET delivery_attempts = 0, delivery_error = NULL, next_delivery_at = NULL, delivery_set_aside_at = NULL "
            + "WHERE delivery_attempts > 0 AND delivered_at IS NULL AND (@id IS NULL OR id = @id)",
            connection);
        command.Parameters.Add(new NpgsqlParameter<Guid?>("id", notificationId));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
