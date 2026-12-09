using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheWanderLustWebAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddNotificationItemPlace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ItemDate",
                table: "UserNotifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ItemSlot",
                table: "UserNotifications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ItemDate",
                table: "PendingNotifications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ItemSlot",
                table: "PendingNotifications",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ItemDate",
                table: "UserNotifications");

            migrationBuilder.DropColumn(
                name: "ItemSlot",
                table: "UserNotifications");

            migrationBuilder.DropColumn(
                name: "ItemDate",
                table: "PendingNotifications");

            migrationBuilder.DropColumn(
                name: "ItemSlot",
                table: "PendingNotifications");
        }
    }
}
