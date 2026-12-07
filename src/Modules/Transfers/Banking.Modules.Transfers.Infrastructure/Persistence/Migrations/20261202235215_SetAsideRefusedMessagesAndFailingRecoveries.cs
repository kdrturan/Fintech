using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Banking.Modules.Transfers.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SetAsideRefusedMessagesAndFailingRecoveries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_outbox_unpublished",
                schema: "transfers",
                table: "outbox");

            migrationBuilder.AddColumn<int>(
                name: "recovery_attempts",
                schema: "transfers",
                table: "transfers",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "recovery_error",
                schema: "transfers",
                table: "transfers",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "recovery_set_aside_at",
                schema: "transfers",
                table: "transfers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "attempts",
                schema: "transfers",
                table: "outbox",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "failed_at",
                schema: "transfers",
                table: "outbox",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_error",
                schema: "transfers",
                table: "outbox",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_attempt_at",
                schema: "transfers",
                table: "outbox",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_outbox_unpublished",
                schema: "transfers",
                table: "outbox",
                column: "id",
                filter: "published_at IS NULL AND failed_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_outbox_unpublished",
                schema: "transfers",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "recovery_attempts",
                schema: "transfers",
                table: "transfers");

            migrationBuilder.DropColumn(
                name: "recovery_error",
                schema: "transfers",
                table: "transfers");

            migrationBuilder.DropColumn(
                name: "recovery_set_aside_at",
                schema: "transfers",
                table: "transfers");

            migrationBuilder.DropColumn(
                name: "attempts",
                schema: "transfers",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "failed_at",
                schema: "transfers",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "last_error",
                schema: "transfers",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "next_attempt_at",
                schema: "transfers",
                table: "outbox");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_unpublished",
                schema: "transfers",
                table: "outbox",
                column: "id",
                filter: "published_at IS NULL");
        }
    }
}
