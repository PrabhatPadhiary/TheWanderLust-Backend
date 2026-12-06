namespace TheWanderLustWebAPI.Models.Dtos
{
    public class CreateTripPlaceDto
    {
        public string PlaceId { get; set; }
        public string PlaceName { get; set; }
        public string? Vicinity { get; set; }
        public double? Rating { get; set; }
        public int? UserRatingsTotal { get; set; }
        public string? PhotoUrl { get; set; }
        public string Category { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public string? Notes { get; set; }

        // A stay (see TripPlace)
        public bool IsCustom { get; set; }
        public DateTime? CheckIn { get; set; }
        public DateTime? CheckOut { get; set; }
        public string? CheckInTime { get; set; }
        public string? CheckOutTime { get; set; }
        public string? BookingUrl { get; set; }
        public string? ConfirmationCode { get; set; }
    }

    /// <summary>
    /// A stay's details, all at once (what's left out is cleared). PlaceName
    /// and PlaceId change only on stays made by hand.
    /// </summary>
    public class UpdateStayDto
    {
        public string? PlaceName { get; set; }
        public string? PlaceId { get; set; }
        public DateTime? CheckIn { get; set; }
        public DateTime? CheckOut { get; set; }
        public string? CheckInTime { get; set; }
        public string? CheckOutTime { get; set; }
        public string? BookingUrl { get; set; }
        public string? ConfirmationCode { get; set; }
        public string? Notes { get; set; }
    }
}
