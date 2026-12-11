using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Banking.Modules.Notifications.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NotificationDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "delivered_at",
                schema: "notifications",
                table: "notifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "delivery_attempts",
                schema: "notifications",
                table: "notifications",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "delivery_error",
                schema: "notifications",
                table: "notifications",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "delivery_set_aside_at",
                schema: "notifications",
                table: "notifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_delivery_at",
                schema: "notifications",
                table: "notifications",
                type: "timestamp with time zone",
                nullable: true);

            // What is already here was told to its users the old way. Left unmarked, the first round would e-mail every
            // customer their whole history.
            migrationBuilder.Sql("UPDATE notifications.notifications SET delivered_at = created_at;");

            migrationBuilder.CreateIndex(
                name: "ix_notifications_undelivered",
                schema: "notifications",
                table: "notifications",
                column: "position",
                filter: "delivered_at IS NULL AND delivery_set_aside_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_notifications_undelivered",
                schema: "notifications",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "delivered_at",
                schema: "notifications",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "delivery_attempts",
                schema: "notifications",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "delivery_error",
                schema: "notifications",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "delivery_set_aside_at",
                schema: "notifications",
                table: "notifications");

            migrationBuilder.DropColumn(
                name: "next_delivery_at",
                schema: "notifications",
                table: "notifications");
        }
    }
}
