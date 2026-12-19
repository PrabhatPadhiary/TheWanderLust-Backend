namespace TheWanderLustWebAPI.Models
{
    /// <summary>
    /// Someone reporting an agency (from its card on a trip): fake, using
    /// another company's name, a scam... Reviewed by a moderator in Reports,
    /// who can remove the agency or dismiss. One report per person per agency.
    /// </summary>
    public class AgencyReport
    {
        public Guid Id { get; set; }
        /// <summary>The agency's owner (AgencyProfile.UserId).</summary>
        public Guid AgencyUserId { get; set; }
        public Guid ReporterId { get; set; }
        public string Reason { get; set; } = "other"; // fake | impersonation | scam | other
        public string? Details { get; set; }
        /// <summary>The trip it was reported from, for context.</summary>
        public Guid? TripId { get; set; }
        public string Status { get; set; } = "open"; // open | resolved
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public User AgencyUser { get; set; }
        public User Reporter { get; set; }
    }
}
