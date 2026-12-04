using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TheWanderLustWebAPI.Migrations
{
    /// <summary>
    /// Deletes the Google content saved by earlier versions: ratings, addresses
    /// and photo links. Can't be undone. Run it only once the version that no
    /// longer uses them is live; the one before would show places without photos.
    /// </summary>
    public partial class ClearSavedGoogleContent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                UPDATE ""Favourites"" SET ""Vicinity"" = NULL, ""Rating"" = NULL, ""UserRatingsTotal"" = NULL, ""PhotoUrl"" = NULL;
                UPDATE ""TripPlaces"" SET ""Vicinity"" = NULL, ""Rating"" = NULL, ""UserRatingsTotal"" = NULL, ""PhotoUrl"" = NULL;
                UPDATE ""TripDestinations"" SET ""PhotoUrl"" = NULL;
                UPDATE ""TripPollOptions"" SET ""PhotoUrl"" = NULL;
                UPDATE ""Trips"" SET ""CoverPhotoUrl"" = NULL
                WHERE ""CoverPhotoUrl"" NOT ILIKE 'http%'
                   OR ""CoverPhotoUrl"" ILIKE '%maps.googleapis.com/maps/api/place/photo%'
                   OR ""CoverPhotoUrl"" ILIKE '%/api/Destinations/photo?%'
                   OR ""CoverPhotoUrl"" ILIKE '%/api/Destinations/place-photo?%'
                   OR ""CoverPhotoUrl"" ILIKE '%googleusercontent.com/place%';
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
