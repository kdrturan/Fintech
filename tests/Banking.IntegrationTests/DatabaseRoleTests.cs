using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// Least privilege in the database (5.6): the application connects as banking_app, which works with rows and nothing
/// else. Whatever an attacker could make the application run, SQL injection included, cannot drop a table, change one,
/// or switch the audit triggers off. The tables belong to banking_owner, which only migrations use.
/// </summary>
public sealed class DatabaseRoleTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_application_connects_as_a_role_of_its_own_that_can_create_nothing()
    {
        await using var connection = await OpenAsync(api.ConnectionString);

        (await ScalarAsync<string>(connection, "SELECT current_user")).ShouldBe(PostgresFixture.Roles.App);
        (await ScalarAsync<bool>(connection, "SELECT rolsuper OR rolcreatedb OR rolcreaterole FROM pg_roles WHERE rolname = current_user")).ShouldBeFalse();
    }

    [Theory]
    [InlineData("ALTER TABLE ledger.accounts ADD COLUMN note text")]
    [InlineData("DROP TABLE notifications.notifications")]
    [InlineData("CREATE TABLE ledger.anything (id int)")]
    [InlineData("CREATE SCHEMA anything")]
    [InlineData("TRUNCATE transfers.transfers")]
    [InlineData("ALTER TABLE audit.records DISABLE TRIGGER USER")]
    [InlineData("CREATE FUNCTION ledger.anything() RETURNS int LANGUAGE sql AS 'SELECT 1'")]
    public async Task The_application_cannot_change_what_the_tables_are(string sql)
    {
        await using var connection = await OpenAsync(api.ConnectionString);
        await using var command = new NpgsqlCommand(sql, connection);

        var refused = await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Cancellation));
        refused.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Every_table_of_every_module_lets_the_application_work_with_its_rows_and_the_evidence_only_grows()
    {
        await using var connection = await OpenAsync(api.OwnerConnectionString);

        // Every table the owner has, whatever migration made it: a new one without privileges would fail here.
        var tables = new List<string>();
        await using (var command = new NpgsqlCommand(
            """
            SELECT format('%I.%I', n.nspname, c.relname)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace JOIN pg_roles r ON r.oid = c.relowner
            WHERE c.relkind IN ('r', 'p') AND r.rolname = 'banking_owner'
            ORDER BY 1
            """,
            connection))
        await using (var reader = await command.ExecuteReaderAsync(Cancellation))
        {
            while (await reader.ReadAsync(Cancellation))
            {
                tables.Add(reader.GetString(0));
            }
        }

        tables.ShouldContain("ledger.accounts");
        tables.ShouldContain("audit.records");
        tables.ShouldContain("idempotency.requests");

        // Kept as evidence: the audit records (5.6) and what the reconciliation found (5.9).
        string[] growOnly = ["audit.records", "ledger.reconciliation_differences", "ledger.reconciliation_runs"];
        growOnly.ShouldBeSubsetOf(tables);

        foreach (var table in tables)
        {
            var growsOnly = growOnly.Contains(table);
            (await HasAsync(connection, table, "SELECT")).ShouldBeTrue(table);
            (await HasAsync(connection, table, "INSERT")).ShouldBeTrue(table);
            (await HasAsync(connection, table, "UPDATE")).ShouldBe(!growsOnly, table);
            (await HasAsync(connection, table, "DELETE")).ShouldBe(!growsOnly, table);
            (await HasAsync(connection, table, "TRUNCATE")).ShouldBeFalse(table);
        }
    }

    private static async Task<bool> HasAsync(NpgsqlConnection connection, string table, string privilege)
    {
        await using var command = new NpgsqlCommand("SELECT has_table_privilege('banking_app', @table, @privilege)", connection);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("privilege", privilege);
        return (bool)(await command.ExecuteScalarAsync(Cancellation))!;
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Cancellation);
        return connection;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Cancellation))!;
    }
}
