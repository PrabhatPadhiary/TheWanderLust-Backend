namespace TheWanderLustWebAPI.Models
{
    /// <summary>
    /// "Riya paid Arjun back ₹600": a repayment between two travellers on a trip.
    /// Not an expense: it doesn't count towards what the trip spent, only
    /// towards who owes whom.
    /// </summary>
    public class TripSettlement
    {
        public Guid Id { get; set; }
        public Guid TripId { get; set; }
        public Guid FromUserId { get; set; }
        public Guid ToUserId { get; set; }
        public decimal Amount { get; set; }
        public DateTime Date { get; set; }
        public Guid CreatedByUserId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public Trip Trip { get; set; }
    }
}
