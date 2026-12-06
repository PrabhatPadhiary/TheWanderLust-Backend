using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheWanderLustWebAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddStayDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BookingUrl",
                table: "TripPlaces",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CheckIn",
                table: "TripPlaces",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CheckInTime",
                table: "TripPlaces",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CheckOut",
                table: "TripPlaces",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CheckOutTime",
                table: "TripPlaces",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConfirmationCode",
                table: "TripPlaces",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsCustom",
                table: "TripPlaces",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "StayRole",
                table: "ItineraryItems",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BookingUrl",
                table: "TripPlaces");

            migrationBuilder.DropColumn(
                name: "CheckIn",
                table: "TripPlaces");

            migrationBuilder.DropColumn(
                name: "CheckInTime",
                table: "TripPlaces");

            migrationBuilder.DropColumn(
                name: "CheckOut",
                table: "TripPlaces");

            migrationBuilder.DropColumn(
                name: "CheckOutTime",
                table: "TripPlaces");

            migrationBuilder.DropColumn(
                name: "ConfirmationCode",
                table: "TripPlaces");

            migrationBuilder.DropColumn(
                name: "IsCustom",
                table: "TripPlaces");

            migrationBuilder.DropColumn(
                name: "StayRole",
                table: "ItineraryItems");
        }
    }
}
