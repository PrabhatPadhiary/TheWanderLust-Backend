namespace TheWanderLustWebAPI.Models
{
    public enum ExpenseCategory
    {
        Stay,
        Food,
        Activity,
        Transport,
        Other
    }

    public class TripExpense
    {
        public Guid Id { get; set; }
        public Guid TripId { get; set; }
        public string Title { get; set; }
        public decimal Amount { get; set; }
        public ExpenseCategory Category { get; set; }
        public DateTime Date { get; set; }
        public string PaidByMemberId { get; set; }
        public string PaidByName { get; set; }
        public string? Notes { get; set; }
        // Who added it. They can edit it even when someone else paid. Null on
        // expenses from before this was saved: only the payer or the owner.
        public Guid? CreatedByUserId { get; set; }
        // Who shares this expense (equally): comma-separated user ids.
        // Null on expenses from before splitting existed: everyone on the trip.
        public string? SplitWith { get; set; }
        // How it's split: null/"equal" (equally between SplitWith), "amount"
        // (each person's own amount) or "percent". For the last two,
        // SplitValues holds JSON [{ userId, value }]: the amounts or percents
        // as entered.
        public string? SplitMode { get; set; }
        public string? SplitValues { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        // Navigation property
        public Trip Trip { get; set; }
    }
}
