#nullable enable
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// A stay's nights in the itinerary: "Check in · Name" on the day of arrival
    /// (afternoon, or at the check-in time) and "Check out · Name" on the day of
    /// leaving (morning, or at the check-out time). Made, moved and removed with
    /// the stay's dates; the caller saves.
    /// </summary>
    public static class StayItinerary
    {
        public const string CheckIn = "checkin";
        public const string CheckOut = "checkout";
        private static readonly Regex Time = new(@"^([01]\d|2[0-3]):[0-5]\d$");

        public static string? CleanTime(string? value)
        {
            var t = value?.Trim();
            return !string.IsNullOrEmpty(t) && Time.IsMatch(t) ? t : null;
        }

        public static DateTime? Day(DateTime? value) =>
            value == null ? null : DateTime.SpecifyKind(value.Value.Date, DateTimeKind.Utc);

        /// <summary>Same parts of the day as the app ("morning" before 12, "afternoon" before 17).</summary>
        private static string SlotFor(string? time, string fallback)
        {
            if (time == null) return fallback;
            var minutes = int.Parse(time[..2]) * 60 + int.Parse(time[3..]);
            return minutes < 12 * 60 ? "morning" : minutes < 17 * 60 ? "afternoon" : "evening";
        }

        public static async Task SyncAsync(AppDbContext db, TripPlace place, Guid tripId)
        {
            var existing = await db.ItineraryItems
                .Where(i => i.TripPlaceId == place.Id && i.StayRole != null)
                .ToListAsync();
            var hasNights = place.CheckIn != null && place.CheckOut != null;
            await Upsert(db, existing, place, tripId, CheckIn, hasNights ? place.CheckIn : null,
                place.CheckInTime, "afternoon", $"Check in · {place.PlaceName}", first: false);
            await Upsert(db, existing, place, tripId, CheckOut, hasNights ? place.CheckOut : null,
                place.CheckOutTime, "morning", $"Check out · {place.PlaceName}", first: true);
        }

        private static async Task Upsert(AppDbContext db, List<ItineraryItem> existing, TripPlace place, Guid tripId,
            string role, DateTime? day, string? time, string fallbackSlot, string title, bool first)
        {
            var item = existing.FirstOrDefault(i => i.StayRole == role);
            if (day == null)
            {
                if (item != null) db.ItineraryItems.Remove(item);
                return;
            }

            var date = Day(day)!.Value;
            var slot = SlotFor(time, fallbackSlot);
            var moved = item == null || item.ScheduledDate.Date != date || item.Slot != slot;
            if (item == null)
            {
                item = new ItineraryItem
                {
                    Id = Guid.NewGuid(),
                    TripId = tripId,
                    TripPlaceId = place.Id,
                    Category = "stay",
                    StayRole = role,
                    CreatedAt = DateTime.UtcNow,
                };
                db.ItineraryItems.Add(item);
            }
            item.DestinationId = place.TripDestinationId;
            item.Title = title.Length > 200 ? title[..200] : title;
            item.ScheduledDate = date;
            item.StartTime = time;
            item.EndTime = null;
            item.Slot = slot;
            if (moved)
            {
                // Checking out starts the morning; checking in ends its part of the day.
                var others = db.ItineraryItems.Where(i => i.TripId == tripId && i.Id != item.Id
                    && i.ScheduledDate == date && i.Slot == slot);
                item.SortOrder = first
                    ? ((await others.MinAsync(i => (int?)i.SortOrder)) ?? 1) - 1
                    : ((await others.MaxAsync(i => (int?)i.SortOrder)) ?? -1) + 1;
            }
        }
    }
}
