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

        // ── A stay (category "stay") ──
        /// <summary>
        /// Made by hand (an Airbnb, a friend's flat), not a Google listing: the
        /// name is the traveller's own, and PlaceId is the Google id of the
        /// address they picked (for the map and directions), or "" for none.
        /// </summary>
        public bool IsCustom { get; set; }
        /// <summary>The night of arrival (a date). With CheckOut: the nights booked.</summary>
        public DateTime? CheckIn { get; set; }
        /// <summary>The day of leaving (a date), after CheckIn.</summary>
        public DateTime? CheckOut { get; set; }
        public string? CheckInTime { get; set; } // "15:00"
        public string? CheckOutTime { get; set; } // "11:00"
        public string? BookingUrl { get; set; }
        public string? ConfirmationCode { get; set; }

        public TripDestination TripDestination { get; set; }
    }
}
