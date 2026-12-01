using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Banking.Modules.Audit.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ChainAuditRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "payload",
                schema: "audit",
                table: "records",
                type: "json",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "jsonb");

            migrationBuilder.AddColumn<byte[]>(
                name: "hash",
                schema: "audit",
                table: "records",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "previous_hash",
                schema: "audit",
                table: "records",
                type: "bytea",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_records_previous_hash",
                schema: "audit",
                table: "records",
                column: "previous_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_records_previous_hash",
                schema: "audit",
                table: "records");

            migrationBuilder.DropColumn(
                name: "hash",
                schema: "audit",
                table: "records");

            migrationBuilder.DropColumn(
                name: "previous_hash",
                schema: "audit",
                table: "records");

            migrationBuilder.AlterColumn<string>(
                name: "payload",
                schema: "audit",
                table: "records",
                type: "jsonb",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "json");
        }
    }
}
