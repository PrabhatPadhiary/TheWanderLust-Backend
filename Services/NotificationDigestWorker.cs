using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Sends the queued trip changes (<see cref="PendingNotification"/>) as push
    /// notifications, grouped: one notification per person, per trip, per kind
    /// of change. A group goes out once that person has stopped for
    /// <see cref="QuietFor"/> (so adding 6 places in a row sends one push:
    /// "Satish added 6 places: ..."), or at the latest <see cref="HoldAtMost"/>
    /// after their first change. Joins go out straight away.
    ///
    /// Likes on a story go the same way, grouped per story (everyone who liked
    /// it meanwhile): "Satish and 4 others liked your story".
    ///
    /// The queue is in the database, so a restart doesn't lose anything: what
    /// was waiting is sent once the server is back.
    ///
    /// No polling: the worker sleeps until a change is queued
    /// (<see cref="NotificationQueueSignal"/>) or the next group is due, so an
    /// idle app doesn't touch the database (and Neon can sleep).
    /// </summary>
    public class NotificationDigestWorker : BackgroundService
    {
        public static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan HoldAtMost = TimeSpan.FromMinutes(10);
        /// <summary>Changes older than this are dropped instead of sent (e.g. after a long outage).</summary>
        private static readonly TimeSpan TooOld = TimeSpan.FromDays(1);
        /// <summary>The bell keeps this much history (cleaned at most daily, while awake anyway).</summary>
        private static readonly TimeSpan KeepInBell = TimeSpan.FromDays(60);
        private static readonly TimeSpan CleanupEvery = TimeSpan.FromDays(1);
        /// <summary>Longest sleep with nothing queued (just so the daily cleanup still happens).</summary>
        private static readonly TimeSpan IdleSleep = TimeSpan.FromDays(1);
        private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(1);
        private DateTime _lastCleanup = DateTime.MinValue;

        private readonly IServiceScopeFactory _scopes;
        private readonly NotificationQueueSignal _signal;
        private readonly ILogger<NotificationDigestWorker> _logger;

        public NotificationDigestWorker(IServiceScopeFactory scopes, NotificationQueueSignal signal,
            ILogger<NotificationDigestWorker> logger)
        {
            _scopes = scopes;
            _signal = signal;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Once at start (anything queued before a restart), then only when
            // woken by a new change or when the next group is due.
            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan sleep;
                try
                {
                    sleep = await SendDueAsync(stoppingToken) ?? IdleSleep;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Push: sending queued notifications failed; will retry");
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

        /// <summary>Sends what's due; returns how long until the next group is due (null: queue empty).</summary>
        private async Task<TimeSpan?> SendDueAsync(CancellationToken ct)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sender = scope.ServiceProvider.GetRequiredService<NotificationSender>();

            var now = DateTime.UtcNow;
            await db.PendingNotifications.Where(p => p.CreatedAt < now - TooOld).ExecuteDeleteAsync(ct);
            if (now - _lastCleanup > CleanupEvery)
            {
                _lastCleanup = now;
                await db.UserNotifications.Where(n => n.CreatedAt < now - KeepInBell).ExecuteDeleteAsync(ct);
            }

            var pending = await db.PendingNotifications.AsNoTracking().OrderBy(p => p.CreatedAt).ToListAsync(ct);
            if (pending.Count == 0) return null;

            // Trip changes: per trip, person and kind. Likes: per story, and
            // customers joining: per trip (everyone's together).
            var groups = pending.GroupBy(p => (
                p.TripId,
                p.JournalId,
                ActorId: p.Kind is NotificationKinds.Likes or NotificationKinds.CustomersJoined ? Guid.Empty : p.ActorId,
                p.Kind)).ToList();
            var due = groups.Where(g => DueAt(g.Key.Kind, g) <= now).ToList();

            // When the earliest group still waiting is due (a little after, so it's surely due then).
            var waiting = groups.Except(due).Select(g => DueAt(g.Key.Kind, g)).ToList();
            TimeSpan? next = waiting.Count == 0
                ? null
                : waiting.Min() - now + TimeSpan.FromSeconds(1);
            if (due.Count == 0) return next;

            var tripIds = due.Where(g => g.Key.TripId != null).Select(g => g.Key.TripId!.Value).Distinct().ToList();
            var journalIds = due.Where(g => g.Key.JournalId != null).Select(g => g.Key.JournalId!.Value).Distinct().ToList();
            var actorIds = due.SelectMany(g => g.Select(p => p.ActorId)).Distinct().ToList();
            var trips = await db.Trips
                .Where(t => tripIds.Contains(t.Id))
                .Select(t => new
                {
                    t.Id,
                    t.Name,
                    t.IsAgencyTrip,
                    MemberIds = t.Members.Select(m => m.UserId).ToList(),
                    // The agency's own people (owner and editors), not its customers.
                    StaffIds = t.Members.Where(m => m.Role == "owner" || m.Role == "member").Select(m => m.UserId).ToList(),
                })
                .ToDictionaryAsync(t => t.Id, ct);
            var journals = await db.Journals
                .Where(j => journalIds.Contains(j.Id) && j.Status == "published" && j.Visibility == "public")
                .Select(j => new { j.Id, j.Title, j.UserId })
                .ToDictionaryAsync(j => j.Id, ct);
            var actors = await db.Users
                .Where(u => actorIds.Contains(u.Id))
                .Select(u => new { u.Id, u.Name })
                .ToDictionaryAsync(u => u.Id, u => u.Name, ct);

            foreach (var group in due)
            {
                var items = group.ToList();
                if (group.Key.Kind == NotificationKinds.CustomersJoined
                    && group.Key.TripId is Guid joinedTripId && trips.TryGetValue(joinedTripId, out var joinedTrip))
                {
                    // Customers who joined from the link, newest first: to the agency's people only.
                    var joiners = items
                        .OrderByDescending(p => p.CreatedAt)
                        .Select(p => p.ActorId)
                        .Distinct()
                        .Where(id => joinedTrip.MemberIds.Contains(id)) // still on the trip
                        .ToList();
                    if (joiners.Count > 0 && joinedTrip.StaffIds.Count > 0)
                    {
                        var names = joiners.Select(id => FirstName(actors.GetValueOrDefault(id))).ToList();
                        await sender.SendAsync(joinedTrip.StaffIds, joinedTrip.Id, joiners[0], NotificationKinds.CustomersJoined,
                            joinedTrip.Name, ComposeCustomersJoined(names));
                    }
                }
                else if (group.Key.TripId is Guid tripId && trips.TryGetValue(tripId, out var trip))
                {
                    // On an agency trip, joins and leaves are the agency's business,
                    // not every customer's ("Riya left the trip" to 40 strangers).
                    var audience = trip.IsAgencyTrip && (group.Key.Kind is NotificationKinds.Joined or NotificationKinds.Left)
                        ? trip.StaffIds
                        : trip.MemberIds;
                    var recipients = audience.Where(id => id != group.Key.ActorId).ToList();
                    var actorName = FirstName(actors.GetValueOrDefault(group.Key.ActorId));
                    var body = Compose(group.Key.Kind, actorName, items);
                    var (day, slot) = group.Key.Kind == NotificationKinds.Itinerary ? WhereInPlan(items) : (null, null);
                    // The newest change's expense / stop: what tapping opens.
                    var targetId = items.Where(p => p.TargetId != null).OrderBy(p => p.CreatedAt).LastOrDefault()?.TargetId;
                    if (recipients.Count > 0 && body != null)
                        await sender.SendAsync(recipients, trip.Id, group.Key.ActorId, group.Key.Kind, trip.Name, body,
                            itemDate: day, itemSlot: slot, targetId: targetId);
                }
                else if (group.Key.JournalId is Guid journalId && journals.TryGetValue(journalId, out var journal)
                         && group.Key.Kind == NotificationKinds.Likes)
                {
                    // Newest liker first (their photo on the bell row).
                    var likers = items
                        .OrderByDescending(p => p.CreatedAt)
                        .Select(p => p.ActorId)
                        .Where(id => id != journal.UserId)
                        .Distinct()
                        .ToList();
                    if (likers.Count > 0)
                    {
                        var names = likers.Select(id => FirstName(actors.GetValueOrDefault(id))).ToList();
                        var title = string.IsNullOrWhiteSpace(journal.Title) ? "Your story" : journal.Title.Trim();
                        await sender.SendAsync(new[] { journal.UserId }, null, likers[0], NotificationKinds.Likes,
                            title, StoryNotifier.ComposeLikes(names), journalId: journal.Id);
                    }
                }

                // Sent (or nobody left to tell): done with these.
                var ids = items.Select(p => p.Id).ToList();
                await db.PendingNotifications.Where(p => ids.Contains(p.Id)).ExecuteDeleteAsync(ct);
            }
            return next;
        }

        /// <summary>
        /// Where a group of itinerary changes is, for tapping the notification:
        /// the day of the latest change that has one, and the part of that day
        /// when all of that day's changes were in the same one.
        /// </summary>
        internal static (DateTime?, string?) WhereInPlan(List<PendingNotification> items)
        {
            var dated = items.Where(p => p.ItemDate != null).OrderBy(p => p.CreatedAt).ToList();
            if (dated.Count == 0) return (null, null);
            var day = dated[^1].ItemDate!.Value.Date;
            var slots = dated.Where(p => p.ItemDate!.Value.Date == day).Select(p => p.ItemSlot).Distinct().ToList();
            return (DateTime.SpecifyKind(day, DateTimeKind.Utc), slots.Count == 1 ? slots[0] : null);
        }

        /// <summary>When a group goes out: joins and leaves at once; others once quiet, or at the latest HoldAtMost after the first.</summary>
        private static DateTime DueAt(string kind, IEnumerable<PendingNotification> items)
        {
            if (kind is NotificationKinds.Joined or NotificationKinds.Left) return DateTime.MinValue;
            var first = items.Min(p => p.CreatedAt);
            var last = items.Max(p => p.CreatedAt);
            var quiet = last + QuietFor;
            var cap = first + HoldAtMost;
            return quiet < cap ? quiet : cap;
        }

        /// <summary>"Riya joined from your link", "Riya and Arjun joined", "3 customers joined: Riya, Arjun and 1 more".</summary>
        internal static string ComposeCustomersJoined(List<string> names) => names.Count switch
        {
            1 => $"{names[0]} joined from your link",
            2 => $"{names[0]} and {names[1]} joined from your link",
            _ => $"{names.Count} customers joined: {List(names, names.Count)}",
        };

        /// <summary>The notification's text, e.g. "Satish added 3 places: Burj Khalifa, Dubai Mall and 1 more".</summary>
        internal static string? Compose(string kind, string actor, List<PendingNotification> items)
        {
            switch (kind)
            {
                case NotificationKinds.Joined:
                    return $"{actor} joined the trip. Say hi and start planning together!";

                case NotificationKinds.Left:
                    return $"{actor} left the trip";

                case NotificationKinds.Places:
                {
                    var names = Names(items);
                    if (items.Count == 1)
                        return names.Count == 1 ? $"{actor} added {names[0]}" : $"{actor} added a place";
                    return $"{actor} added {items.Count} places: {List(names, items.Count)}";
                }

                case NotificationKinds.Expenses:
                {
                    if (items.Count == 1)
                    {
                        var e = items[0];
                        var what = string.IsNullOrWhiteSpace(e.ItemName) ? "an expense" : $"an expense: {e.ItemName}";
                        return e.Detail == null ? $"{actor} added {what}" : $"{actor} added {what} ({e.Detail})";
                    }
                    return $"{actor} added {items.Count} expenses: {List(Names(items), items.Count)}";
                }

                case NotificationKinds.Itinerary:
                {
                    // A rearrange usually comes with another change (adding an
                    // item shifts the rest): only count it when it's all there is.
                    var changes = items.Where(i => i.Change != "arranged").ToList();
                    if (changes.Count == 0)
                        return $"{actor} rearranged the itinerary";
                    if (changes.All(i => i.Change == "added"))
                    {
                        if (changes.Count == 1)
                        {
                            var name = changes[0].ItemName;
                            return string.IsNullOrWhiteSpace(name)
                                ? $"{actor} added a plan to the itinerary"
                                : $"{actor} added {name} to the itinerary";
                        }
                        return $"{actor} added {changes.Count} plans to the itinerary: {List(Names(changes), changes.Count)}";
                    }
                    if (changes.Count == 1)
                    {
                        var c = changes[0];
                        var name = string.IsNullOrWhiteSpace(c.ItemName) ? null : c.ItemName;
                        return c.Change switch
                        {
                            "removed" => $"{actor} removed a plan from the itinerary",
                            _ => name == null ? $"{actor} updated the itinerary" : $"{actor} updated {name} in the itinerary",
                        };
                    }
                    return $"{actor} made {changes.Count} changes to the itinerary";
                }

                default:
                    return null;
            }
        }

        private static List<string> Names(List<PendingNotification> items) => items
            .Select(i => i.ItemName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!.Trim())
            .Distinct()
            .ToList();

        /// <summary>"A, B and 3 more" (the total counts unnamed ones too).</summary>
        private static string List(List<string> names, int total)
        {
            var shown = names.Take(2).ToList();
            var rest = total - shown.Count;
            if (shown.Count == 0) return $"{total} items";
            if (rest <= 0) return shown.Count == 1 ? shown[0] : $"{shown[0]} and {shown[1]}";
            return $"{string.Join(", ", shown)} and {rest} more";
        }

        private static string FirstName(string? name)
        {
            var first = (name ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return string.IsNullOrEmpty(first) ? "Someone" : first;
        }
    }
}
