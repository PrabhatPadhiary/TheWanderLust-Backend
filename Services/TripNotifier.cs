using System.Globalization;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Decides which trip changes the rest of the trip hears about by push, and
    /// queues them (<see cref="PendingNotification"/>). NotificationDigestWorker
    /// groups and sends them. Called from TripLiveUpdatesFilter after a
    /// successful change; never fails the request.
    ///
    /// Notified: someone joins, adds a place, adds an expense, or changes the
    /// itinerary. Everything else (checklist, dates, stops...) only updates live.
    /// </summary>
    public class TripNotifier
    {
        private readonly AppDbContext _dbContext;
        private readonly NotificationQueueSignal _signal;
        private readonly ILogger<TripNotifier> _logger;

        public TripNotifier(AppDbContext dbContext, NotificationQueueSignal signal, ILogger<TripNotifier> logger)
        {
            _dbContext = dbContext;
            _signal = signal;
            _logger = logger;
        }

        /// <param name="controller">e.g. "TripPlaces"</param>
        /// <param name="action">e.g. "Add"</param>
        /// <param name="change">"added", "updated", "removed", "joined"</param>
        /// <param name="result">What the action returned (for the item's name / amount).</param>
        public async Task QueueAsync(Guid tripId, Guid actorId, string controller, string action, string change,
            string? itemName, object? result)
        {
            var kind = (controller, action) switch
            {
                ("Invitations", "Join") => NotificationKinds.Joined,
                ("TripMembers", "Leave") => NotificationKinds.Left,
                ("TripPlaces", "Add") => NotificationKinds.Places,
                ("TripExpenses", "Create") => NotificationKinds.Expenses,
                // Not DeleteOutsideRange: that runs by itself when the trip's dates change.
                ("Itinerary", "Create" or "Update" or "Delete" or "Arrange") => NotificationKinds.Itinerary,
                _ => null,
            };
            if (kind == null) return;

            try
            {
                string? detail = null;
                if (kind == NotificationKinds.Expenses
                    && result?.GetType().GetProperty("Amount")?.GetValue(result) is decimal amount)
                {
                    var currency = _dbContext.Trips.Where(t => t.Id == tripId).Select(t => t.Currency).FirstOrDefault();
                    detail = FormatAmount(amount, currency);
                }

                var (itemDate, itemSlot) = kind == NotificationKinds.Itinerary ? WhereInPlan(result) : (null, null);
                // What tapping opens: the expense, or the stop the place went to.
                Guid? targetId = kind switch
                {
                    NotificationKinds.Expenses => result?.GetType().GetProperty("Id")?.GetValue(result) as Guid?,
                    NotificationKinds.Places => result?.GetType().GetProperty("DestinationId")?.GetValue(result) as Guid?,
                    _ => null,
                };

                _dbContext.PendingNotifications.Add(new PendingNotification
                {
                    Id = Guid.NewGuid(),
                    TripId = tripId,
                    ActorId = actorId,
                    Kind = kind,
                    Change = action == "Arrange" ? "arranged" : change,
                    ItemName = Truncate(itemName, 200),
                    Detail = detail,
                    ItemDate = itemDate,
                    ItemSlot = itemSlot,
                    TargetId = targetId,
                    CreatedAt = DateTime.UtcNow,
                });
                await _dbContext.SaveChangesAsync();
                _signal.Wake(); // the worker works out when to send it
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Push: couldn't queue a notification for trip {TripId}", tripId);
            }
        }

        /// <summary>
        /// A customer joined an agency trip from its public link: queued for the
        /// agency's own people, grouped (NotificationDigestWorker) into e.g.
        /// "3 customers joined: Riya, Arjun and 1 more". Never fails the request.
        /// </summary>
        public async Task QueueCustomerJoinedAsync(Guid tripId, Guid customerId)
        {
            try
            {
                _dbContext.PendingNotifications.Add(new PendingNotification
                {
                    Id = Guid.NewGuid(),
                    TripId = tripId,
                    ActorId = customerId,
                    Kind = NotificationKinds.CustomersJoined,
                    Change = "joined",
                    CreatedAt = DateTime.UtcNow,
                });
                await _dbContext.SaveChangesAsync();
                _signal.Wake();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Push: couldn't queue a customer join for trip {TripId}", tripId);
            }
        }

        /// <summary>
        /// Where an itinerary change is: its day and part of the day, from what
        /// the action returned (one item, or a list from Arrange: then the day /
        /// part only when they're all the same).
        /// </summary>
        private static (DateTime?, string?) WhereInPlan(object? result)
        {
            if (result == null) return (null, null);
            var items = result is System.Collections.IEnumerable list and not string
                ? list.Cast<object>().ToList()
                : new List<object> { result };
            var dates = new HashSet<DateTime>();
            var slots = new HashSet<string?>();
            foreach (var item in items)
            {
                var type = item.GetType();
                if (type.GetProperty("ScheduledDate")?.GetValue(item) is DateTime d) dates.Add(d.Date);
                else return (null, null);
                slots.Add(SlotOf(type.GetProperty("Slot")?.GetValue(item) as string,
                    type.GetProperty("StartTime")?.GetValue(item) as string));
            }
            if (dates.Count != 1) return (null, null);
            var date = DateTime.SpecifyKind(dates.First(), DateTimeKind.Utc);
            return (date, slots.Count == 1 ? slots.First() : null);
        }

        /// <summary>The item's part of the day: its slot, or from its start time (as the app does).</summary>
        internal static string? SlotOf(string? slot, string? startTime)
        {
            if (!string.IsNullOrWhiteSpace(slot)) return slot;
            if (startTime == null) return "anytime";
            var parts = startTime.Split(':');
            if (!int.TryParse(parts[0], out var hour)) return "anytime";
            return hour < 12 ? "morning" : hour < 17 ? "afternoon" : "evening";
        }

        internal static string FormatAmount(decimal amount, string? currency)
        {
            var number = amount % 1 == 0
                ? amount.ToString("#,0", CultureInfo.InvariantCulture)
                : amount.ToString("#,0.00", CultureInfo.InvariantCulture);
            var symbol = currency?.ToUpperInvariant() switch
            {
                "INR" => "₹",
                "USD" => "$",
                "EUR" => "€",
                "GBP" => "£",
                "JPY" => "¥",
                null or "" => null,
                // Trips store a symbol ("₹"); a code ("AED") gets a space.
                var c => c.Trim().Length <= 2 ? c.Trim() : c.Trim() + " ",
            };
            return symbol + number;
        }

        private static string? Truncate(string? s, int max) =>
            s == null || s.Length <= max ? s : s[..max];
    }
}
