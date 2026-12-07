using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Banking.Modules.Identity.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SetAsideRefusedOutboxMessages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_outbox_unpublished",
                schema: "identity",
                table: "outbox");

            migrationBuilder.AddColumn<int>(
                name: "attempts",
                schema: "identity",
                table: "outbox",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "failed_at",
                schema: "identity",
                table: "outbox",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_error",
                schema: "identity",
                table: "outbox",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_attempt_at",
                schema: "identity",
                table: "outbox",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_outbox_unpublished",
                schema: "identity",
                table: "outbox",
                column: "id",
                filter: "published_at IS NULL AND failed_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_outbox_unpublished",
                schema: "identity",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "attempts",
                schema: "identity",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "failed_at",
                schema: "identity",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "last_error",
                schema: "identity",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "next_attempt_at",
                schema: "identity",
                table: "outbox");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_unpublished",
                schema: "identity",
                table: "outbox",
                column: "id",
                filter: "published_at IS NULL");
        }
    }
}
