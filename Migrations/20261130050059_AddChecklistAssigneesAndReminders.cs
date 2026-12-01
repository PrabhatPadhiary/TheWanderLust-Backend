using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheWanderLustWebAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddChecklistAssigneesAndReminders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AssignMode",
                table: "TripChecklistItems",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AssigneeIds",
                table: "TripChecklistItems",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DoneByIds",
                table: "TripChecklistItems",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReminderAt",
                table: "TripChecklistItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReminderSentAt",
                table: "TripChecklistItems",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AssignMode",
                table: "TripChecklistItems");

            migrationBuilder.DropColumn(
                name: "AssigneeIds",
                table: "TripChecklistItems");

            migrationBuilder.DropColumn(
                name: "DoneByIds",
                table: "TripChecklistItems");

            migrationBuilder.DropColumn(
                name: "ReminderAt",
                table: "TripChecklistItems");

            migrationBuilder.DropColumn(
                name: "ReminderSentAt",
                table: "TripChecklistItems");
        }
    }
}
