using Banking.Modules.Audit.Infrastructure;
using Banking.Modules.Identity.Infrastructure;
using Banking.Modules.Ledger.Infrastructure;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Transfers.Infrastructure;
using Banking.Web.Idempotency;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Banking.IntegrationTests.PostgresFixture))]

namespace Banking.IntegrationTests;

/// <summary>Connection strings for one test database: as the application connects, and as the owner of its tables.</summary>
/// <param name="App">banking_app: works with rows. The API under test connects as this one.</param>
/// <param name="Owner">banking_owner: may change the tables. For tests that break things on purpose.</param>
public sealed record TestDatabase(string App, string Owner);

/// <summary>
/// One disposable PostgreSQL container shared by every test in the assembly. The roles come from db/init, as in docker
/// compose; migrations run once, as the owner, into a template database; every test class then gets its own copy of it
/// (<see cref="CreateDatabaseAsync"/>), so classes can run in parallel without seeing each other's data. See docs/adr/0016.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    /// <summary>The roles of db/init/01-roles.sql.</summary>
    public static class Roles
    {
        public const string Owner = "banking_owner";

        public const string App = "banking_app";
    }

    private const string TemplateDatabase = "banking_template";

    // The concurrency tests open many connections at once; the default limit of 100 is shared by all classes.
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18-alpine")
        .WithCommand("-c", "max_connections=300")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();

        await ExecuteAsync(ConnectionString, await ScriptAsync("01-roles.sql"));
        await ExecuteAsync(ConnectionString, $"CREATE DATABASE {TemplateDatabase}");
        await ExecuteAsync(ConnectionStringFor(TemplateDatabase), await ScriptAsync("02-privileges.sql"));

        // Migrations run as the owner, so the owner owns what they create, and the default privileges give the rows to
        // the application.
        var template = ConnectionStringFor(TemplateDatabase, Roles.Owner);

        var services = new ServiceCollection()
            .AddIdempotency(template)
            .AddIdentityModule(template, new ConfigurationBuilder().Build())
            .AddLedgerModule(template, new ConfigurationBuilder().Build())
            .AddTransfersModule(template, new ConfigurationBuilder().Build())
            .AddNotificationsModule(template, new ConfigurationBuilder().Build())
            .AddAuditModule(template, new ConfigurationBuilder().Build())
            .BuildServiceProvider();

        await using (services)
        {
            await services.MigrateIdempotencyDatabaseAsync(CancellationToken.None);
            await services.MigrateIdentityDatabaseAsync(CancellationToken.None);
            await services.MigrateLedgerDatabaseAsync(CancellationToken.None);
            await services.MigrateTransfersDatabaseAsync(CancellationToken.None);
            await services.MigrateNotificationsDatabaseAsync(CancellationToken.None);
            await services.MigrateAuditDatabaseAsync(CancellationToken.None);
        }

        // PostgreSQL refuses to copy a database that has open connections, and the pool keeps them open.
        NpgsqlConnection.ClearAllPools();
    }

    /// <summary>A fresh database with every migration applied, copied from the template in about 100 ms.</summary>
    public async Task<TestDatabase> CreateDatabaseAsync()
    {
        var name = $"test_{Guid.NewGuid():N}";
        await ExecuteAsync(ConnectionString, $"CREATE DATABASE {name} TEMPLATE {TemplateDatabase}");

        // The copy has the template's tables and default privileges, but not its database privileges: those belong to
        // the database itself. The script says it: run in each database.
        await ExecuteAsync(ConnectionStringFor(name), await ScriptAsync("02-privileges.sql"));
        return new TestDatabase(ConnectionStringFor(name, Roles.App), ConnectionStringFor(name, Roles.Owner));
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    /// <summary>As the superuser of the container, or as one of the bank's roles (their passwords are those of db/init).</summary>
    private string ConnectionStringFor(string database, string? role = null) =>
        new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            Database = database,
            Username = role ?? new NpgsqlConnectionStringBuilder(ConnectionString).Username,
            Password = role ?? new NpgsqlConnectionStringBuilder(ConnectionString).Password,
        }.ConnectionString;

    private static Task<string> ScriptAsync(string name) =>
        File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "db", name));

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
