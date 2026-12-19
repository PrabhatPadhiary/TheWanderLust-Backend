namespace TheWanderLustWebAPI.Models
{
    /// <summary>
    /// A travel agency's business details, on the account of whoever runs it
    /// (same login as everyone; this is what makes it an agency account).
    /// Shown on its trips: the public page's header and contact buttons, and
    /// the "Your agency" card for customers on the trip.
    /// </summary>
    public class AgencyProfile
    {
        /// <summary>The account's user id (one profile per account).</summary>
        public Guid UserId { get; set; }
        public string Name { get; set; } = "";
        /// <summary>Logo (Cloudinary, in "agencies/{userId}"), or null.</summary>
        public string? LogoUrl { get; set; }
        /// <summary>Phone to call, as typed (e.g. "+91 98765 43210").</summary>
        public string? Phone { get; set; }
        /// <summary>WhatsApp number, digits with country code (e.g. "919876543210").</summary>
        public string? WhatsApp { get; set; }
        public string? Email { get; set; }
        public string? Website { get; set; }
        /// <summary>Where they're based (e.g. "Manali, Himachal Pradesh").</summary>
        public string? City { get; set; }
        /// <summary>
        /// When Wayraa checked this agency (a moderator, after talking to them):
        /// its trips show "Verified". Cleared if the name or phone changes.
        /// </summary>
        public DateTime? VerifiedAt { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        public User User { get; set; } = null!;
    }
}
