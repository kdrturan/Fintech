using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Banking.Modules.Audit.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The application role may add audit records and read them, nothing else (faz-5-kararlar §7). The triggers of
    /// InitialAudit stay: they stop whoever still holds the privilege, as the owner does. Where the role does not exist,
    /// in a database set up before 5.6 without db/init, there is nothing to take back.
    /// </summary>
    public partial class RestrictAuditRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT FROM pg_roles WHERE rolname = 'banking_app') THEN
                        REVOKE UPDATE, DELETE, TRUNCATE ON audit.records FROM banking_app;
                    END IF;
                END
                $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT FROM pg_roles WHERE rolname = 'banking_app') THEN
                        GRANT UPDATE, DELETE ON audit.records TO banking_app;
                    END IF;
                END
                $$;
                """);
        }
    }
}
