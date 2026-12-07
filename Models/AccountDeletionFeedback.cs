namespace TheWanderLustWebAPI.Models
{
    /// <summary>
    /// Why someone deleted their account, if they said. Optional, and kept
    /// with nothing that points back to the person (no user id, no email):
    /// the account itself is gone.
    /// </summary>
    public class AccountDeletionFeedback
    {
        /// <summary>The reasons the app offers.</summary>
        public static readonly string[] Reasons =
            { "not_using", "missing_feature", "privacy", "other_app", "other" };

        public Guid Id { get; set; }
        /// <summary>One of <see cref="Reasons"/>.</summary>
        public string Reason { get; set; }
        /// <summary>Their own words, if they wrote any.</summary>
        public string? Note { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
