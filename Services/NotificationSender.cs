using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// The one way a notification goes out: saved to each person's bell
    /// (<see cref="UserNotification"/>), then pushed to their phones. Keeping
    /// both in one place means the bell and the pushes always match.
    /// </summary>
    public class NotificationSender
    {
        private readonly AppDbContext _dbContext;
        private readonly PushService _push;
        private readonly ILogger<NotificationSender> _logger;

        public NotificationSender(AppDbContext dbContext, PushService push, ILogger<NotificationSender> logger)
        {
            _dbContext = dbContext;
            _push = push;
            _logger = logger;
        }

        /// <param name="recipients">Who gets it (leave out whoever caused it).</param>
        /// <param name="type">"joined", "left", "places", "expenses", "itinerary", "announcement", "poll", "likes", "comment", "reply".</param>
        /// <param name="title">The trip's name, or the story's title.</param>
        /// <param name="journalId">The story, for likes / comments / replies (tapping opens it).</param>
        public async Task SendAsync(IEnumerable<Guid> recipients, Guid? tripId, Guid? actorId, string type,
            string title, string body, string? pushTitle = null, Guid? journalId = null,
            DateTime? itemDate = null, string? itemSlot = null, Guid? targetId = null)
        {
            var userIds = recipients.Distinct().ToList();
            if (userIds.Count == 0) return;

            try
            {
                var now = DateTime.UtcNow;
                _dbContext.UserNotifications.AddRange(userIds.Select(userId => new UserNotification
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    TripId = tripId,
                    JournalId = journalId,
                    ActorId = actorId,
                    Type = type,
                    Title = Truncate(title, 200),
                    Body = Truncate(body, 600),
                    ItemDate = itemDate,
                    ItemSlot = itemSlot,
                    TargetId = targetId,
                    CreatedAt = now,
                }));
                await _dbContext.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                // Still push: the phone matters more than the bell.
                _logger.LogWarning(ex, "Notifications: couldn't save to the bell");
            }

            // Itinerary changes also say where ("day": yyyy-MM-dd, "slot"), so
            // tapping opens the itinerary on that day, at that part of it.
            // What to open: targetId (the expense, the stop or the poll).
            // "side": which side of the app it's for ("agency": an agency trip
            // you run; else "personal"), so tapping switches sides first.
            if (journalId != null)
            {
                await _push.SendToUsersAsync(userIds, pushTitle ?? title, body,
                    new { type, journalId, journalTitle = title, side = "personal" });
                return;
            }

            var agencyIds = type == NotificationKinds.AgencyVerified
                ? userIds.ToHashSet()
                : await AgencySideAsync(tripId, userIds);
            foreach (var (ids, side) in new[]
                     {
                         (userIds.Where(id => !agencyIds.Contains(id)).ToList(), "personal"),
                         (userIds.Where(agencyIds.Contains).ToList(), "agency"),
                     })
            {
                if (ids.Count == 0) continue;
                await _push.SendToUsersAsync(ids, pushTitle ?? title, body, new
                {
                    type,
                    tripId,
                    tripName = title,
                    day = itemDate?.ToString("yyyy-MM-dd"),
                    slot = itemSlot,
                    targetId,
                    side,
                });
            }
        }

        /// <summary>Who of these runs the (agency) trip: on it, and not as a customer (viewer).</summary>
        private async Task<HashSet<Guid>> AgencySideAsync(Guid? tripId, List<Guid> userIds)
        {
            if (tripId == null) return new HashSet<Guid>();
            try
            {
                var isAgency = await _dbContext.Trips.Where(t => t.Id == tripId).Select(t => t.IsAgencyTrip).FirstOrDefaultAsync();
                if (!isAgency) return new HashSet<Guid>();
                var customers = await _dbContext.TripMembers
                    .Where(m => m.TripId == tripId && m.Role == "viewer" && userIds.Contains(m.UserId))
                    .Select(m => m.UserId)
                    .ToListAsync();
                return userIds.Except(customers).ToHashSet();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Notifications: couldn't tell which side a push is for");
                return new HashSet<Guid>();
            }
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
