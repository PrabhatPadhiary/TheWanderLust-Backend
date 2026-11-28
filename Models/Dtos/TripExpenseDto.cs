using System.Text.Json.Serialization;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Models.Dtos
{
    public class CreateTripExpenseDto
    {
        public string Title { get; set; }
        public decimal Amount { get; set; }
        public string Category { get; set; }   // "stay" | "food" | "activity" | "transport" | "other"
        public DateTime Date { get; set; }
        public string PaidByMemberId { get; set; }
        public string PaidByName { get; set; }
        public string? Notes { get; set; }
        // Who shares it equally; null or empty = everyone on the trip.
        public List<Guid>? SplitWith { get; set; }
        // "equal" (default), "amount" or "percent"; the last two use SplitValues.
        public string? SplitMode { get; set; }
        public List<SplitValueDto>? SplitValues { get; set; }
    }

    public class UpdateTripExpenseDto
    {
        public string? Title { get; set; }
        public decimal? Amount { get; set; }
        public string? Category { get; set; }  // "stay" | "food" | "activity" | "transport" | "other"
        public DateTime? Date { get; set; }
        public string? PaidByMemberId { get; set; }
        public string? PaidByName { get; set; }
        public string? Notes { get; set; }
        public List<Guid>? SplitWith { get; set; }
        public string? SplitMode { get; set; }
        public List<SplitValueDto>? SplitValues { get; set; }
    }

    /// <summary>One person's part: an amount or a percent, depending on the split mode.</summary>
    public class SplitValueDto
    {
        public Guid UserId { get; set; }
        public decimal Value { get; set; }
    }

    public class CreateTripSettlementDto
    {
        public Guid FromUserId { get; set; }
        public Guid ToUserId { get; set; }
        public decimal Amount { get; set; }
        public DateTime? Date { get; set; }
    }
}
