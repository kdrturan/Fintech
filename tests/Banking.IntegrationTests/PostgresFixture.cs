using Banking.Ops;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Banking.IntegrationTests.PostgresFixture))]

namespace Banking.IntegrationTests;

/// <summary>Connection strings for one test database: as the application connects, and as the owner of its tables.</summary>
/// <param name="App">banking_app or notifications_app: works with rows. The application under test connects as this one.</param>
/// <param name="Owner">banking_owner or notifications_owner: may change the tables. For tests that break things on purpose.</param>
public sealed record TestDatabase(string App, string Owner);

/// <summary>
/// One disposable PostgreSQL container shared by every test in the assembly. The roles come from db/init, as in docker
/// compose; migrations run once, as the owner, into a template database for the bank and one for the Notifications service;
/// every test class then gets its own copy (<see cref="CreateDatabaseAsync"/>, <see cref="CreateNotificationsDatabaseAsync"/>),
/// so classes can run in parallel without seeing each other's data. See docs/adr/0016.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    /// <summary>The roles of db/init/01-roles.sql.</summary>
    public static class Roles
    {
        public const string Owner = "banking_owner";

        public const string App = "banking_app";

        public const string NotificationsOwner = "notifications_owner";

        public const string NotificationsApp = "notifications_app";
    }

    private const string TemplateDatabase = "banking_template";

    private const string NotificationsTemplateDatabase = "notifications_template";

    private const string BankPrivileges = "02-privileges.sql";

    private const string NotificationsPrivileges = "notifications/privileges.sql";

    // The concurrency tests open many connections at once, and every class keeps pools for up to two databases; the
    // default limit of 100 is shared by them all.
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18-alpine")
        .WithCommand("-c", "max_connections=800")
        .WithEnvironment("BANKING_OWNER_PASSWORD", PasswordOf(Roles.Owner))
        .WithEnvironment("BANKING_APP_PASSWORD", PasswordOf(Roles.App))
        .WithEnvironment("NOTIFICATIONS_OWNER_PASSWORD", PasswordOf(Roles.NotificationsOwner))
        .WithEnvironment("NOTIFICATIONS_APP_PASSWORD", PasswordOf(Roles.NotificationsApp))
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();

        await ExecuteAsync(ConnectionString, await ScriptAsync("01-roles.sql"));
        await SetRolePasswordsAsync();
        await ExecuteAsync(ConnectionString, $"CREATE DATABASE {TemplateDatabase}");
        await ExecuteAsync(ConnectionStringFor(TemplateDatabase), await ScriptAsync(BankPrivileges));
        await ExecuteAsync(ConnectionString, $"CREATE DATABASE {NotificationsTemplateDatabase}");
        await ExecuteAsync(ConnectionStringFor(NotificationsTemplateDatabase), await ScriptAsync(NotificationsPrivileges));

        // Migrations run as the owner, so the owner owns what they create, and the default privileges give the rows to
        // the application. The same code as in a deployment: Banking.Ops database migrate.
        await DatabaseMigration.MigrateBankAsync(ConnectionStringFor(TemplateDatabase, Roles.Owner), CancellationToken.None);
        await MigrateNotificationsAsync(ConnectionStringFor(NotificationsTemplateDatabase, Roles.NotificationsOwner));

        // PostgreSQL refuses to copy a database that has open connections, and the pool keeps them open.
        NpgsqlConnection.ClearAllPools();
    }

    /// <summary>A fresh database of the bank with every migration applied, copied from the template in about 100 ms.</summary>
    public Task<TestDatabase> CreateDatabaseAsync() =>
        CreateAsync(TemplateDatabase, BankPrivileges, Roles.App, Roles.Owner);

    /// <summary>The same for the Notifications service: a database of its own, with roles of its own.</summary>
    public Task<TestDatabase> CreateNotificationsDatabaseAsync() =>
        CreateAsync(NotificationsTemplateDatabase, NotificationsPrivileges, Roles.NotificationsApp, Roles.NotificationsOwner);

    /// <summary>The service's database as db/init leaves it: roles and privileges, not a table yet.</summary>
    public Task<TestDatabase> CreateEmptyNotificationsDatabaseAsync() =>
        CreateAsync("template1", NotificationsPrivileges, Roles.NotificationsApp, Roles.NotificationsOwner);

    /// <summary>The Notifications module's migrations, into whichever database; before 6.4 that was the bank's.</summary>
    public static Task MigrateNotificationsAsync(string owner) =>
        DatabaseMigration.MigrateNotificationsAsync(owner, CancellationToken.None);

    /// <summary>Runs db/move-notifications.sh in the container, as docs/move-notifications.md says.</summary>
    public async Task<(long ExitCode, string Output)> MoveNotificationsAsync(string sourceDatabase, string targetDatabase)
    {
        var script = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "db", "move-notifications.sh"));
        await _container.CopyAsync(script, "/usr/local/bin/move-notifications.sh");
        var superuser = new NpgsqlConnectionStringBuilder(ConnectionString).Username;
        var result = await _container.ExecAsync(
        [
            "sh",
            "/usr/local/bin/move-notifications.sh",
            $"dbname={sourceDatabase} user={superuser}",
            $"dbname={targetDatabase} user={Roles.NotificationsOwner}",
        ]);
        return (result.ExitCode ?? -1, result.Stdout + result.Stderr);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private async Task<TestDatabase> CreateAsync(string template, string privileges, string app, string owner)
    {
        var name = $"test_{Guid.NewGuid():N}";
        await ExecuteAsync(ConnectionString, $"CREATE DATABASE {name} TEMPLATE {template}");

        // The copy has the template's tables and default privileges, but not its database privileges: those belong to
        // the database itself. The script says it: run in each database.
        await ExecuteAsync(ConnectionStringFor(name), await ScriptAsync(privileges));
        return new TestDatabase(ConnectionStringFor(name, app), ConnectionStringFor(name, owner));
    }

    /// <summary>As the superuser of the container, or as one of the bank's roles.</summary>
    private string ConnectionStringFor(string database, string? role = null) =>
        new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            Database = database,
            Username = role ?? new NpgsqlConnectionStringBuilder(ConnectionString).Username,
            Password = role is not null ? PasswordOf(role) : new NpgsqlConnectionStringBuilder(ConnectionString).Password,
        }.ConnectionString;

    /// <summary>
    /// Not the local defaults of 01-roles.sql: outside Development the applications refuse those, and some tests run them
    /// there. Anything fresh for the run will do.
    /// </summary>
    private static string PasswordOf(string role) => $"{role}-{RunId}";

    private static string RunId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>db/init/04-role-passwords.sh, as the image runs it on a fresh volume.</summary>
    private async Task SetRolePasswordsAsync()
    {
        const string Path = "/tmp/04-role-passwords.sh";
        await _container.CopyAsync(await File.ReadAllBytesAsync(System.IO.Path.Combine(AppContext.BaseDirectory, "db", "init", "04-role-passwords.sh")), Path);
        var result = await _container.ExecAsync(["sh", Path]);
        result.ExitCode.ShouldBe(0, result.Stderr);
    }

    private static Task<string> ScriptAsync(string name) =>
        File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "db", "init", name));

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
