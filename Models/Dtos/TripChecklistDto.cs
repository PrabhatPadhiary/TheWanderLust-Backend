namespace TheWanderLustWebAPI.Models.Dtos
{
    public class CreateTripChecklistItemDto
    {
        public string Title { get; set; }
        public string Category { get; set; } = "other";
        public DateTime? DueDate { get; set; }
        public Guid? AssignedToUserId { get; set; }
        public int Order { get; set; }
        /// <summary>"anyone" | "people" | "everyone" (with AssigneeUserIds for "people").</summary>
        public string? AssignMode { get; set; }
        public List<Guid>? AssigneeUserIds { get; set; }
        public DateTime? ReminderAt { get; set; }
    }

    public class UpdateTripChecklistItemDto
    {
        public string? Title { get; set; }
        public string? Category { get; set; }
        public DateTime? DueDate { get; set; }
        /// <summary>True removes the due date (DueDate is ignored).</summary>
        public bool? ClearDueDate { get; set; }
        /// <summary>Guid.Empty unassigns.</summary>
        public Guid? AssignedToUserId { get; set; }
        public bool? IsCompleted { get; set; }
        public int? Order { get; set; }
        /// <summary>"anyone" | "people" | "everyone"; when given, replaces AssignedToUserId.</summary>
        public string? AssignMode { get; set; }
        public List<Guid>? AssigneeUserIds { get; set; }
        public DateTime? ReminderAt { get; set; }
        /// <summary>True removes the reminder (ReminderAt is ignored).</summary>
        public bool? ClearReminder { get; set; }
    }
}
