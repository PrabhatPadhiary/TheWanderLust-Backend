#nullable enable
namespace TheWanderLustWebAPI.Models
{
    /// <summary>
    /// A saved place with coordinates from Google. Google allows keeping those
    /// for 30 days: <see cref="CoordinatesAt"/> says when they were fetched (set
    /// by AppDbContext on save), see PlaceCoordinates and CoordinateExpiryWorker.
    /// </summary>
    public interface IPlaceCoordinates
    {
        string? GoogleId { get; }
        double? Latitude { get; set; }
        double? Longitude { get; set; }
        /// <summary>When they were fetched, or last asked for if Google has none.</summary>
        DateTime? CoordinatesAt { get; set; }
    }
}
