namespace TheWanderLustWebAPI.Models
{
    public class TripChecklistItem
    {
        public Guid Id { get; set; }
        public Guid TripId { get; set; }
        public string Title { get; set; }
        public string Category { get; set; } = "other"; // "packing", "bookings", "documents", "money", "safety", "other"
        public DateTime? DueDate { get; set; }
        public Guid? AssignedToUserId { get; set; }
        public bool IsCompleted { get; set; } = false;
        public DateTime? CompletedAt { get; set; }
        public Guid? CompletedByUserId { get; set; }
        public Guid CreatedByUserId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public int Order { get; set; }

        // Who's sorting it. Null/"anyone": nobody in particular, or the one
        // person in AssignedToUserId. "people": everyone in AssigneeIds;
        // "everyone": all the trip's editors. In those two, each person ticks
        // their own (DoneByIds) and the item is done once all of them have.
        public string? AssignMode { get; set; }
        /// <summary>"people": comma-separated user ids.</summary>
        public string? AssigneeIds { get; set; }
        /// <summary>"people" / "everyone": who has ticked it off (comma-separated user ids).</summary>
        public string? DoneByIds { get; set; }

        /// <summary>When to remind whoever hasn't done it yet (UTC; the app sends the evening before the due date, in the phone's time).</summary>
        public DateTime? ReminderAt { get; set; }
        public DateTime? ReminderSentAt { get; set; }

        // Navigation properties
        public Trip Trip { get; set; }
        public User? AssignedToUser { get; set; }
        public User? CompletedByUser { get; set; }
        public User CreatedByUser { get; set; }
    }
}
