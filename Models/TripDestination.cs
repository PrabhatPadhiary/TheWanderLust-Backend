namespace TheWanderLustWebAPI.Models
{
    public class TripDestination : IPlaceCoordinates
    {
        public Guid Id { get; set; }
        public string GooglePlaceId { get; set; }
        public Guid TripId { get; set; }
        public string Name { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public DateTime? CoordinatesAt { get; set; }
        string? IPlaceCoordinates.GoogleId => GooglePlaceId;
        // No longer saved: Google's terms don't allow keeping it.
        public string? PhotoUrl { get; set; }
        public int Order { get; set; } = 0;
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        // Navigation properties
        public Trip Trip { get; set; }
        public ICollection<TripPlace> Places { get; set; } = new List<TripPlace>();
    }
}
