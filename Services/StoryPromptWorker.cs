using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// The day after a trip ends (about 10am India time), asks everyone on it
    /// who hasn't written a story about it yet: "How was Coorg? Share your
    /// story". Through NotificationSender, so it's a push and a bell entry;
    /// tapping it opens the story composer with the trip already picked.
    ///
    /// Each trip is asked about once (Trip.StoryPromptSentAt). Trips that
    /// ended well before (e.g. the first run after this shipped, or a trip
    /// whose dates were moved into the past) are marked without sending.
    ///
    /// Sleeps until the next trip's prompt is due (at most MaxSleep, since
    /// trip dates can change meanwhile), so the database can sleep too.
    /// </summary>
    public class StoryPromptWorker : BackgroundService
    {
        public const string Kind = "story_prompt";
        /// <summary>Sent this long after the end date's midnight (UTC): 10:00 in India.</summary>
        private static readonly TimeSpan SendAfterEnd = TimeSpan.FromHours(24 + 4.5);
        /// <summary>Prompts this late are dropped, not sent.</summary>
        private static readonly TimeSpan TooLate = TimeSpan.FromDays(2);
        private static readonly TimeSpan MaxSleep = TimeSpan.FromHours(12);
        private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(10);

        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<StoryPromptWorker> _logger;

        public StoryPromptWorker(IServiceScopeFactory scopes, ILogger<StoryPromptWorker> logger)
        {
            _scopes = scopes;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan sleep;
                try
                {
                    sleep = await SendDueAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Story prompts: sending failed; will retry");
                    sleep = RetryAfterError;
                }

                try
                {
                    await Task.Delay(sleep, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>Sends what's due; returns how long to sleep.</summary>
        private async Task<TimeSpan> SendDueAsync(CancellationToken ct)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sender = scope.ServiceProvider.GetRequiredService<NotificationSender>();
            var now = DateTime.UtcNow;
            var dueBy = now - SendAfterEnd;          // ended on or before this: due
            var staleBy = dueBy - TooLate;           // ended before this: too late

            // Too late to ask: mark them, quietly.
            await db.Trips
                .Where(t => t.StoryPromptSentAt == null && t.EndDate != null && t.EndDate < staleBy)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.StoryPromptSentAt, now), ct);

            var due = await db.Trips
                .Where(t => t.StoryPromptSentAt == null && t.EndDate != null && t.EndDate <= dueBy)
                .ToListAsync(ct);

            foreach (var trip in due)
            {
                trip.StoryPromptSentAt = now;

                // Everyone on the trip, except whoever already wrote about it.
                var people = await db.TripMembers
                    .Where(m => m.TripId == trip.Id)
                    .Select(m => m.UserId)
                    .ToListAsync(ct);
                people.Add(trip.UserId);
                var wrote = await db.Journals
                    .Where(j => j.TripId == trip.Id)
                    .Select(j => j.UserId)
                    .ToListAsync(ct);
                var recipients = people.Distinct().Where(id => !wrote.Contains(id)).ToList();
                if (recipients.Count == 0) continue;

                var where = (trip.PrimaryDestination ?? "").Split(',')[0].Trim();
                if (where.Length == 0) where = trip.Name;
                await sender.SendAsync(recipients, trip.Id, null, Kind, trip.Name,
                    $"How was {where}? Share your story and the places you loved, so other travellers can find them.",
                    pushTitle: $"How was {where}?");
            }

            if (due.Count > 0) await db.SaveChangesAsync(ct);

            // Sleep until the next trip's prompt is due.
            var nextEnd = await db.Trips
                .Where(t => t.StoryPromptSentAt == null && t.EndDate != null)
                .MinAsync(t => t.EndDate, ct);
            if (nextEnd == null) return MaxSleep;
            var wait = nextEnd.Value + SendAfterEnd - DateTime.UtcNow;
            if (wait < TimeSpan.FromSeconds(30)) return TimeSpan.FromSeconds(30);
            return wait > MaxSleep ? MaxSleep : wait;
        }
    }
}
