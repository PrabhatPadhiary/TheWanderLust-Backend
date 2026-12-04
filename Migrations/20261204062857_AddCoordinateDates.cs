using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheWanderLustWebAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddCoordinateDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CoordinatesAt",
                table: "TripPlaces",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CoordinatesAt",
                table: "TripDestinations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CoordinatesAt",
                table: "JournalPlaces",
                type: "timestamp with time zone",
                nullable: true);

            // Existing coordinates get dates spread over the last 20 days, so
            // they're refreshed a few at a time over the coming weeks and not all
            // at once (each is a Google request).
            foreach (var table in new[] { "TripPlaces", "TripDestinations", "JournalPlaces" })
                migrationBuilder.Sql($@"UPDATE ""{table}"" SET ""CoordinatesAt"" = now() - random() * interval '20 days' WHERE ""Latitude"" IS NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CoordinatesAt",
                table: "TripPlaces");

            migrationBuilder.DropColumn(
                name: "CoordinatesAt",
                table: "TripDestinations");

            migrationBuilder.DropColumn(
                name: "CoordinatesAt",
                table: "JournalPlaces");
        }
    }
}
