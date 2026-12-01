using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Controllers;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Sends checklist reminders ("Due tomorrow: Phone charger") at the time
    /// the app asked for (the evening before the due date, in the phone's own
    /// time), to whoever on the item hasn't done it yet. Through
    /// NotificationSender, so it lands in the bell too.
    ///
    /// Sleeps until the next reminder is due, or until one is set
    /// (<see cref="ChecklistReminderSignal"/>): no polling, so Neon can sleep.
    /// </summary>
    public class ChecklistReminderWorker : BackgroundService
    {
        public const string Kind = "reminder";
        /// <summary>Reminders this late (e.g. after a long outage) are dropped, not sent.</summary>
        private static readonly TimeSpan TooLate = TimeSpan.FromHours(12);
        private static readonly TimeSpan IdleSleep = TimeSpan.FromDays(1);
        private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(5);

        private readonly IServiceScopeFactory _scopes;
        private readonly ChecklistReminderSignal _signal;
        private readonly ILogger<ChecklistReminderWorker> _logger;

        public ChecklistReminderWorker(IServiceScopeFactory scopes, ChecklistReminderSignal signal,
            ILogger<ChecklistReminderWorker> logger)
        {
            _scopes = scopes;
            _signal = signal;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan sleep;
                try
                {
                    sleep = await SendDueAsync(stoppingToken) ?? IdleSleep;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Checklist reminders: sending failed; will retry");
                    sleep = RetryAfterError;
                }

                try
                {
                    await _signal.WaitAsync(sleep, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>Sends what's due; returns how long until the next one (null: none waiting).</summary>
        private async Task<TimeSpan?> SendDueAsync(CancellationToken ct)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sender = scope.ServiceProvider.GetRequiredService<NotificationSender>();
            var now = DateTime.UtcNow;

            var due = await db.TripChecklistItems
                .Where(c => c.ReminderAt != null && c.ReminderSentAt == null && c.ReminderAt <= now)
                .ToListAsync(ct);

            foreach (var item in due)
            {
                item.ReminderSentAt = now;
                if (item.IsCompleted || item.ReminderAt < now - TooLate) continue;

                var trip = await db.Trips
                    .Where(t => t.Id == item.TripId)
                    .Select(t => new { t.Name })
                    .FirstOrDefaultAsync(ct);
                if (trip == null) continue;

                var editors = await db.TripMembers
                    .Where(m => m.TripId == item.TripId && (m.Role == "owner" || m.Role == "member"))
                    .Select(m => m.UserId)
                    .ToListAsync(ct);

                // Whoever on it hasn't done it yet; one person; or nobody in
                // particular: whoever added it.
                var participants = TripChecklistController.Participants(item, editors);
                List<Guid> recipients;
                if (participants != null)
                {
                    var done = TripChecklistController.ParseIds(item.DoneByIds);
                    recipients = participants.Where(id => !done.Contains(id)).ToList();
                }
                else if (item.AssignedToUserId.HasValue)
                {
                    recipients = new List<Guid> { item.AssignedToUserId.Value };
                }
                else
                {
                    recipients = new List<Guid> { item.CreatedByUserId };
                }
                recipients = recipients.Where(editors.Contains).ToList();
                if (recipients.Count == 0) continue;

                var when = item.DueDate.HasValue && item.ReminderAt.HasValue
                    && item.DueDate.Value.Date == item.ReminderAt.Value.Date.AddDays(1)
                    ? "Due tomorrow" : "Due soon";
                await sender.SendAsync(recipients, item.TripId, null, Kind, trip.Name,
                    $"{when}: {item.Title}", pushTitle: $"Checklist · {trip.Name}");
            }

            if (due.Count > 0) await db.SaveChangesAsync(ct);

            var next = await db.TripChecklistItems
                .Where(c => c.ReminderAt != null && c.ReminderSentAt == null && !c.IsCompleted)
                .MinAsync(c => c.ReminderAt, ct);
            if (next == null) return null;
            var wait = next.Value - DateTime.UtcNow;
            return wait < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : (wait > IdleSleep ? IdleSleep : wait);
        }
    }
}
