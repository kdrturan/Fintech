using Banking.Ops;
using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// <c>Banking.Ops database migrate</c> (6.6), the step that runs before a new version starts. Every test database is made
/// by the same code (<see cref="PostgresFixture"/>); here are the command around it and the right to run it.
/// </summary>
public sealed class DatabaseMigrationTests(PostgresFixture postgres)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task It_brings_an_empty_database_up_to_date_and_a_second_run_changes_nothing()
    {
        var database = await postgres.CreateEmptyNotificationsDatabaseAsync();

        for (var run = 0; run < 2; run++)
        {
            var (exit, output) = await MigrateAsync("notifications", ("ConnectionStrings__Notifications", database.Owner));
            exit.ShouldBe(0, output);
            output.ShouldContain("up to date");
        }

        // The application's role can work with what the owner made.
        await using var connection = new NpgsqlConnection(database.App);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM notifications.notifications", connection);
        (await command.ExecuteScalarAsync(Cancellation)).ShouldBe(0L);
    }

    [Fact]
    public async Task The_applications_own_role_cannot_run_it()
    {
        var database = await postgres.CreateEmptyNotificationsDatabaseAsync();

        var refused = await Should.ThrowAsync<PostgresException>(() => MigrateAsync("notifications", ("ConnectionStrings__Notifications", database.App)));

        refused.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Theory]
    [InlineData("bank", "ConnectionStrings__Banking")]
    [InlineData("notifications", "ConnectionStrings__Notifications")]
    public async Task It_says_which_setting_is_missing(string database, string setting)
    {
        var (exit, output) = await MigrateAsync(database);

        exit.ShouldBe(2);
        output.ShouldContain(setting);
    }

    [Fact]
    public async Task It_knows_two_databases()
    {
        var (exit, output) = await MigrateAsync("payments");

        exit.ShouldBe(2);
        output.ShouldContain("Usage");
    }

    private static async Task<(int Exit, string Output)> MigrateAsync(string database, params (string Name, string Value)[] settings)
    {
        await using var output = new StringWriter();
        var exit = await OpsCommands.RunAsync(
            ["database", "migrate", database],
            name => settings.FirstOrDefault(setting => setting.Name == name).Value,
            output,
            Cancellation);
        return (exit, output.ToString());
    }
}
