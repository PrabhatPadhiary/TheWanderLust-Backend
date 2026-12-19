namespace TheWanderLustWebAPI.Models.Dtos
{
    public class CreateTripDto
    {
        public string Name { get; set; }
        public string? Description { get; set; }
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public string? CoverPhotoUrl { get; set; }
        public int TravelersCount { get; set; }
        public string? PrimaryDestination { get; set; }
        public decimal? TotalBudget { get; set; }
        public string? Currency { get; set; }
        public CreateTripDestinationDto Destination { get; set; }
        /// <summary>
        /// Agency accounts: true = an agency trip, false = a personal one (the app's
        /// agency / personal mode). Null (older apps, the website) = an agency trip
        /// whenever the account has an agency profile.
        /// </summary>
        public bool? IsAgencyTrip { get; set; }
    }

    public class UpdateTripDto
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public string? CoverPhotoUrl { get; set; }
        public int? TravelersCount { get; set; }
        public string? PrimaryDestination { get; set; }
        public decimal? TotalBudget { get; set; }
        public string? Currency { get; set; }
    }

    public class SetTripBudgetDto
    {
        public decimal TotalBudget { get; set; }
        public string? Currency { get; set; }
    }

    public class UpdateDestinationDateDto
    {
        public Guid DestinationId { get; set; }
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
    }
}
