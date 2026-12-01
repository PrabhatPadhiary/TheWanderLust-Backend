using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;
using TheWanderLustWebAPI.Models.Dtos;
using TheWanderLustWebAPI.Services;

namespace TheWanderLustWebAPI.Controllers
{
    /// <summary>
    /// A trip's checklist. Everyone on the trip can read it; owners and editors
    /// ("member") can change it.
    ///
    /// Who's sorting an item (AssignMode): nobody in particular / one person
    /// (AssignedToUserId), several people ("people"), or everyone who can edit
    /// the trip ("everyone"). With several people each ticks their own, and the
    /// item is done once they all have.
    /// </summary>
    [ApiController]
    [Route("api/trips/{tripId}/checklist")]
    [Authorize]
    public class TripChecklistController : ControllerBase
    {
        private static readonly string[] ValidCategories = { "packing", "bookings", "documents", "money", "safety", "other" };
        private const string ModePeople = "people";
        private const string ModeEveryone = "everyone";

        private readonly AppDbContext _dbContext;
        private readonly ChecklistReminderSignal _reminders;

        public TripChecklistController(AppDbContext dbContext, ChecklistReminderSignal reminders)
        {
            _dbContext = dbContext;
            _reminders = reminders;
        }

        /// <summary>
        /// Get all checklist items for a trip. All members can view.
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> GetAll(Guid tripId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");

            var items = await _dbContext.TripChecklistItems
                .Where(c => c.TripId == tripId)
                .OrderBy(c => c.Order)
                .ThenBy(c => c.CreatedAt)
                .ToListAsync();
            var people = await LoadPeople(tripId, items);
            return Ok(items.Select(i => Shape(i, people)));
        }

        /// <summary>
        /// What you've had on your other trips' checklists (most recent first,
        /// one per name), for suggestions as you type: "Phone charger, from
        /// your Kyoto trip".
        /// </summary>
        [HttpGet("from-other-trips")]
        public async Task<IActionResult> FromOtherTrips(Guid tripId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var myTrips = _dbContext.TripMembers
                .Where(m => m.UserId == userId.Value && m.TripId != tripId)
                .Select(m => m.TripId);

            var rows = await _dbContext.TripChecklistItems
                .Where(c => myTrips.Contains(c.TripId))
                .OrderByDescending(c => c.CreatedAt)
                .Select(c => new { c.Title, c.Category, TripName = c.Trip.Name })
                .Take(600)
                .ToListAsync();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = rows
                .Where(r => !string.IsNullOrWhiteSpace(r.Title) && seen.Add(r.Title.Trim()))
                .Take(250)
                .Select(r => new { title = r.Title.Trim(), category = r.Category, tripName = r.TripName });
            return Ok(result);
        }

        /// <summary>
        /// Create a checklist item. Owner and members can create.
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> Create(Guid tripId, [FromBody] CreateTripChecklistItemDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto?.Title))
                return BadRequest("Title is required.");

            var category = string.IsNullOrWhiteSpace(dto.Category) ? "other" : dto.Category.ToLower();
            if (!ValidCategories.Contains(category))
                return BadRequest("Category must be one of: packing, bookings, documents, money, safety, other.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var item = new TripChecklistItem
            {
                Id = Guid.NewGuid(),
                TripId = tripId,
                Title = dto.Title.Trim(),
                Category = category,
                DueDate = dto.DueDate.HasValue ? DateTime.SpecifyKind(dto.DueDate.Value, DateTimeKind.Utc) : null,
                CreatedByUserId = userId.Value,
                CreatedAt = DateTime.UtcNow,
                Order = dto.Order,
                ReminderAt = dto.ReminderAt.HasValue ? DateTime.SpecifyKind(dto.ReminderAt.Value, DateTimeKind.Utc) : null,
            };

            var editors = await EditorIds(tripId);
            var assignError = dto.AssignMode != null
                ? Assign(item, dto.AssignMode, dto.AssigneeUserIds, editors)
                : Assign(item, dto.AssignedToUserId.HasValue ? ModePeople : "anyone",
                    dto.AssignedToUserId.HasValue ? new List<Guid> { dto.AssignedToUserId.Value } : null, editors);
            if (assignError != null)
                return BadRequest(assignError);

            _dbContext.TripChecklistItems.Add(item);
            await _dbContext.SaveChangesAsync();
            if (item.ReminderAt != null) _reminders.Wake();

            var people = await LoadPeople(tripId, new[] { item });
            return Ok(Shape(item, people));
        }

        /// <summary>
        /// Update a checklist item (title, category, due date, who's sorting
        /// it, reminder, completion, order). Owner and members can update.
        /// </summary>
        [HttpPut("{id}")]
        public async Task<IActionResult> Update(Guid tripId, Guid id, [FromBody] UpdateTripChecklistItemDto dto)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var item = await _dbContext.TripChecklistItems
                .FirstOrDefaultAsync(c => c.Id == id && c.TripId == tripId);

            if (item == null)
                return NotFound("Checklist item not found.");

            if (!string.IsNullOrWhiteSpace(dto.Title))
                item.Title = dto.Title.Trim();

            if (!string.IsNullOrWhiteSpace(dto.Category))
            {
                var category = dto.Category.ToLower();
                if (!ValidCategories.Contains(category))
                    return BadRequest("Category must be one of: packing, bookings, documents, money, safety, other.");
                item.Category = category;
            }

            if (dto.ClearDueDate == true)
                item.DueDate = null;
            else if (dto.DueDate.HasValue)
                item.DueDate = DateTime.SpecifyKind(dto.DueDate.Value, DateTimeKind.Utc);

            var editors = await EditorIds(tripId);
            if (dto.AssignMode != null)
            {
                var error = Assign(item, dto.AssignMode, dto.AssigneeUserIds, editors);
                if (error != null) return BadRequest(error);
            }
            else if (dto.AssignedToUserId.HasValue)
            {
                // Older clients: one person (the empty id: nobody).
                var error = dto.AssignedToUserId.Value == Guid.Empty
                    ? Assign(item, "anyone", null, editors)
                    : Assign(item, ModePeople, new List<Guid> { dto.AssignedToUserId.Value }, editors);
                if (error != null) return BadRequest(error);
            }

            if (dto.ClearReminder == true)
            {
                item.ReminderAt = null;
                item.ReminderSentAt = null;
            }
            else if (dto.ReminderAt.HasValue)
            {
                var at = DateTime.SpecifyKind(dto.ReminderAt.Value, DateTimeKind.Utc);
                if (item.ReminderAt != at) item.ReminderSentAt = null; // a new time: remind again
                item.ReminderAt = at;
            }

            if (dto.Order.HasValue)
                item.Order = dto.Order.Value;

            if (dto.IsCompleted.HasValue)
                SetAll(item, dto.IsCompleted.Value, userId.Value, editors);

            await _dbContext.SaveChangesAsync();
            if (item.ReminderAt != null && item.ReminderSentAt == null) _reminders.Wake();

            var people = await LoadPeople(tripId, new[] { item });
            return Ok(Shape(item, people));
        }

        /// <summary>
        /// Tick or untick an item. With several people on it, you tick your own
        /// (it's done once everyone has); someone not on it ticks it for all.
        /// </summary>
        [HttpPatch("{id}/toggle")]
        public async Task<IActionResult> ToggleComplete(Guid tripId, Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var item = await _dbContext.TripChecklistItems
                .FirstOrDefaultAsync(c => c.Id == id && c.TripId == tripId);

            if (item == null)
                return NotFound("Checklist item not found.");

            var editors = await EditorIds(tripId);
            var participants = Participants(item, editors);
            if (participants != null && participants.Contains(userId.Value))
            {
                var done = ParseIds(item.DoneByIds);
                if (!done.Remove(userId.Value)) done.Add(userId.Value);
                item.DoneByIds = JoinIds(done);
                Recompute(item, participants, userId.Value);
            }
            else
            {
                SetAll(item, !IsDone(item, editors), userId.Value, editors);
            }

            await _dbContext.SaveChangesAsync();

            var people = await LoadPeople(tripId, new[] { item });
            return Ok(Shape(item, people));
        }

        /// <summary>
        /// Delete a checklist item. Owner and members can delete.
        /// </summary>
        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(Guid tripId, Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var item = await _dbContext.TripChecklistItems
                .FirstOrDefaultAsync(c => c.Id == id && c.TripId == tripId);

            if (item == null)
                return NotFound("Checklist item not found.");

            _dbContext.TripChecklistItems.Remove(item);
            await _dbContext.SaveChangesAsync();

            return Ok(new { message = "Checklist item deleted." });
        }

        // ── Who's sorting it ──────────────────────────────────────────────

        /// <summary>Sets who's sorting it; returns an error message, or null.</summary>
        private static string? Assign(TripChecklistItem item, string mode, List<Guid>? ids, List<Guid> editors)
        {
            mode = (mode ?? "anyone").Trim().ToLower();
            var picked = (ids ?? new List<Guid>()).Where(g => g != Guid.Empty).Distinct().ToList();
            if (picked.Any(g => !editors.Contains(g)))
                return "Only people who can edit this trip can be given things to sort.";

            switch (mode)
            {
                case ModeEveryone:
                    item.AssignMode = ModeEveryone;
                    item.AssigneeIds = null;
                    item.AssignedToUserId = null;
                    break;
                case ModePeople when picked.Count > 1:
                    item.AssignMode = ModePeople;
                    item.AssigneeIds = JoinIds(picked);
                    item.AssignedToUserId = null;
                    break;
                case ModePeople when picked.Count == 1:
                    // One person: the plain single assignment (the website shows it too).
                    item.AssignMode = null;
                    item.AssigneeIds = null;
                    item.AssignedToUserId = picked[0];
                    break;
                case "anyone":
                case ModePeople:
                    item.AssignMode = null;
                    item.AssigneeIds = null;
                    item.AssignedToUserId = null;
                    break;
                default:
                    return "Assign mode must be one of: anyone, people, everyone.";
            }

            var participants = Participants(item, editors);
            if (participants == null)
            {
                item.DoneByIds = null;
            }
            else
            {
                // Keep the ticks of people still on it.
                var done = ParseIds(item.DoneByIds).Where(participants.Contains).ToList();
                item.DoneByIds = JoinIds(done);
                Recompute(item, participants, null);
            }
            return null;
        }

        /// <summary>Who ticks their own (null: one shared tick).</summary>
        internal static List<Guid>? Participants(TripChecklistItem item, List<Guid> editors) => item.AssignMode switch
        {
            ModeEveryone => editors,
            ModePeople => ParseIds(item.AssigneeIds),
            _ => null,
        };

        private static bool IsDone(TripChecklistItem item, List<Guid> editors)
        {
            var participants = Participants(item, editors);
            if (participants == null) return item.IsCompleted;
            var done = ParseIds(item.DoneByIds);
            return participants.Count > 0 && participants.All(done.Contains);
        }

        private static void Recompute(TripChecklistItem item, List<Guid> participants, Guid? by)
        {
            var done = ParseIds(item.DoneByIds);
            var complete = participants.Count > 0 && participants.All(done.Contains);
            if (complete && !item.IsCompleted)
            {
                item.CompletedAt = DateTime.UtcNow;
                item.CompletedByUserId = by;
            }
            else if (!complete)
            {
                item.CompletedAt = null;
                item.CompletedByUserId = null;
            }
            item.IsCompleted = complete;
        }

        /// <summary>Done (or not) for everyone on it at once.</summary>
        private static void SetAll(TripChecklistItem item, bool done, Guid by, List<Guid> editors)
        {
            var participants = Participants(item, editors);
            if (participants != null)
            {
                item.DoneByIds = done ? JoinIds(participants) : null;
                Recompute(item, participants, by);
                return;
            }
            item.IsCompleted = done;
            item.CompletedAt = done ? DateTime.UtcNow : null;
            item.CompletedByUserId = done ? by : null;
        }

        // ── Shape sent to the app ─────────────────────────────────────────

        private record Person(Guid Id, string Name, string? PhotoUrl);

        private sealed class People
        {
            public List<Guid> Editors = new();
            public Dictionary<Guid, Person> ById = new();
        }

        private async Task<People> LoadPeople(Guid tripId, IEnumerable<TripChecklistItem> items)
        {
            var members = await _dbContext.TripMembers
                .Where(m => m.TripId == tripId)
                .Select(m => new { m.UserId, m.Role, m.User.Name, m.User.PhotoUrl })
                .ToListAsync();
            var people = new People
            {
                Editors = members.Where(m => m.Role == "owner" || m.Role == "member").Select(m => m.UserId).ToList(),
                ById = members.ToDictionary(m => m.UserId, m => new Person(m.UserId, m.Name, m.PhotoUrl)),
            };
            // People who left the trip but are still on an item.
            var missing = items
                .SelectMany(i => ParseIds(i.AssigneeIds).Concat(i.AssignedToUserId.HasValue ? new[] { i.AssignedToUserId.Value } : Array.Empty<Guid>()))
                .Where(g => !people.ById.ContainsKey(g))
                .Distinct()
                .ToList();
            if (missing.Count > 0)
            {
                var others = await _dbContext.Users
                    .Where(u => missing.Contains(u.Id))
                    .Select(u => new Person(u.Id, u.Name, u.PhotoUrl))
                    .ToListAsync();
                foreach (var p in others) people.ById[p.Id] = p;
            }
            return people;
        }

        private static object Shape(TripChecklistItem item, People people)
        {
            var participants = Participants(item, people.Editors);
            var done = ParseIds(item.DoneByIds);
            var assignees = participants?
                .Select(id => new
                {
                    userId = id,
                    name = people.ById.TryGetValue(id, out var p) ? p.Name : "Former traveller",
                    photoUrl = people.ById.TryGetValue(id, out var q) ? q.PhotoUrl : null,
                    done = done.Contains(id),
                })
                .ToList();
            people.ById.TryGetValue(item.AssignedToUserId ?? Guid.Empty, out var single);
            return new
            {
                item.Id,
                item.TripId,
                item.Title,
                item.Category,
                item.DueDate,
                item.AssignedToUserId,
                AssignedToName = single?.Name,
                AssignedToPhotoUrl = single?.PhotoUrl,
                AssignMode = item.AssignMode ?? (item.AssignedToUserId.HasValue ? ModePeople : "anyone"),
                Assignees = assignees,
                DoneCount = participants?.Count(done.Contains),
                AssigneeCount = participants?.Count,
                IsCompleted = IsDone(item, people.Editors),
                item.CompletedAt,
                item.CompletedByUserId,
                item.CreatedByUserId,
                item.CreatedAt,
                item.Order,
                item.ReminderAt,
            };
        }

        // ── Helpers ───────────────────────────────────────────────────────

        internal static List<Guid> ParseIds(string? csv) => string.IsNullOrWhiteSpace(csv)
            ? new List<Guid>()
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .Distinct()
                .ToList();

        private static string? JoinIds(IEnumerable<Guid> ids)
        {
            var list = ids.Distinct().ToList();
            return list.Count == 0 ? null : string.Join(",", list);
        }

        private async Task<List<Guid>> EditorIds(Guid tripId) => await _dbContext.TripMembers
            .Where(m => m.TripId == tripId && (m.Role == "owner" || m.Role == "member"))
            .Select(m => m.UserId)
            .ToListAsync();

        private async Task<Guid?> GetCurrentUserId()
        {
            var firebaseUid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(firebaseUid))
                return null;

            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.FirebaseId == firebaseUid);
            return user?.Id;
        }

        private async Task<string?> GetMemberRole(Guid tripId, Guid userId)
        {
            var member = await _dbContext.TripMembers
                .FirstOrDefaultAsync(m => m.TripId == tripId && m.UserId == userId);
            return member?.Role;
        }
    }
}
