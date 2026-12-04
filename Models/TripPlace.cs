namespace TheWanderLustWebAPI.Models
{
    public class TripPlace : IPlaceCoordinates
    {
        public Guid Id { get; set; }
        public Guid TripDestinationId { get; set; }
        public string PlaceId { get; set; }
        public string PlaceName { get; set; }
        // No longer saved: Google's terms don't allow keeping these.
        public string? Vicinity { get; set; }
        public double? Rating { get; set; }
        public int? UserRatingsTotal { get; set; }
        public string? PhotoUrl { get; set; }
        public string Category { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public DateTime? CoordinatesAt { get; set; }
        string? IPlaceCoordinates.GoogleId => PlaceId;

        public string? Notes { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public TripDestination TripDestination { get; set; }
    }
}
