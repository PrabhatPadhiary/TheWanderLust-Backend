using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheWanderLustWebAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddExpenseSplitModes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SplitMode",
                table: "TripExpenses",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SplitValues",
                table: "TripExpenses",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SplitMode",
                table: "TripExpenses");

            migrationBuilder.DropColumn(
                name: "SplitValues",
                table: "TripExpenses");
        }
    }
}
