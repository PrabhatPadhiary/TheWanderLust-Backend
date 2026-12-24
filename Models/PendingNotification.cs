namespace TheWanderLustWebAPI.Models
{
    /// <summary>
    /// A trip change waiting to be pushed to the rest of the trip. Changes by
    /// the same person, on the same trip, of the same kind, are sent together
    /// as one notification once that person stops for a while
    /// (see NotificationDigestWorker), so adding 6 places sends one push, not 6.
    ///
    /// Also likes on a story (JournalId set, TripId null): all likes on the
    /// same story go together, "Satish and 4 others liked your story".
    /// </summary>
    public class PendingNotification
    {
        public Guid Id { get; set; }
        public Guid? TripId { get; set; }
        /// <summary>Set for likes on a story (then TripId is null).</summary>
        public Guid? JournalId { get; set; }
        /// <summary>Who made the change (they don't get notified about it).</summary>
        public Guid ActorId { get; set; }
        /// <summary>See <see cref="NotificationKinds"/>.</summary>
        public string Kind { get; set; }
        /// <summary>"added", "updated", "removed", "joined" or "left".</summary>
        public string Change { get; set; }
        /// <summary>The place / expense / itinerary item's name, when known.</summary>
        public string? ItemName { get; set; }
        /// <summary>Extra text for the message, e.g. an expense's amount.</summary>
        public string? Detail { get; set; }
        /// <summary>Itinerary changes: the day it's on, so tapping the notification opens that day.</summary>
        public DateTime? ItemDate { get; set; }
        /// <summary>Itinerary changes: the part of the day ("morning", "afternoon", "evening", "anytime").</summary>
        public string? ItemSlot { get; set; }
        /// <summary>What to open: the expense (expenses) or the stop the place was added to (places).</summary>
        public Guid? TargetId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public Trip? Trip { get; set; }
        public Journal? Journal { get; set; }
        public User Actor { get; set; }
    }

    public static class NotificationKinds
    {
        public const string Joined = "joined";
        public const string Left = "left";
        public const string Places = "places";
        public const string Expenses = "expenses";
        public const string Itinerary = "itinerary";
        // Agency trips: customers joining from the public link, grouped, to the agency's own people.
        public const string CustomersJoined = "customers_joined";
        // To an agency's owner, when a moderator verifies it (the agency side's bell).
        public const string AgencyVerified = "agency_verified";
        // Stories (sent to the story's author / the comment's author).
        public const string Likes = "likes";
        public const string Comment = "comment";
        public const string Reply = "reply";
        // Sent to the rest of a trip when someone posts a story from it.
        public const string TripStory = "trip_story";
    }
}
