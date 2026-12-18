using TheWanderLustWebAPI.Services;
using FirebaseAdmin.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TheWanderLustWebAPI.Settings;
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Controllers
{
    /// <summary>
    /// The signed-in user's own profile: details, travel stats, display name,
    /// and deleting the account.
    /// </summary>
    [ApiController]
    [Route("api/users")]
    [Authorize]
    public class UsersController : ControllerBase
    {
        private const int MaxNameLength = 60;
        private const string FormerTraveller = "Former traveller";
        private readonly AppDbContext _dbContext;
        private readonly CloudinaryService _cloudinaryService;
        private readonly ILogger<UsersController> _logger;
        private readonly ModerationService _moderation;

        public UsersController(AppDbContext dbContext, CloudinaryService cloudinaryService, ILogger<UsersController> logger,
            ModerationService moderation)
        {
            _moderation = moderation;
            _dbContext = dbContext;
            _cloudinaryService = cloudinaryService;
            _logger = logger;
        }

        /// <summary>
        /// Profile plus travel stats. Trips count every trip the user is on
        /// (owned or joined); destinations are distinct places across them.
        /// </summary>
        // ─── Blocking ─────────────────────────────────────────────────────────

        /// <summary>
        /// Block someone: you stop seeing their stories and comments anywhere.
        /// They aren't told.
        /// </summary>
        [EnableRateLimiting(RateLimits.Safety)]
        [HttpPost("{id:guid}/block")]
        public async Task<IActionResult> Block(Guid id)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();
            if (id == user.Id)
                return BadRequest("You can't block yourself.");
            if (!await _dbContext.Users.AnyAsync(u => u.Id == id))
                return NotFound("User not found.");
            if (!await _dbContext.UserBlocks.AnyAsync(b => b.BlockerId == user.Id && b.BlockedId == id))
            {
                _dbContext.UserBlocks.Add(new UserBlock { Id = Guid.NewGuid(), BlockerId = user.Id, BlockedId = id });
                await _dbContext.SaveChangesAsync();
            }
            return Ok(new { blocked = true });
        }

        private static readonly HashSet<string> ReportReasons = new(StringComparer.OrdinalIgnoreCase)
        {
            "spam", "inappropriate", "harassment", "false_info", "other",
        };

        /// <summary>
        /// Report someone's profile (name, photo or bio). A moderator reviews
        /// it. Reporting again updates your report.
        /// </summary>
        [EnableRateLimiting(RateLimits.Safety)]
        [HttpPost("{id:guid}/report")]
        public async Task<IActionResult> Report(Guid id, [FromBody] ReportUserDto dto)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();
            if (id == user.Id)
                return BadRequest("You can't report yourself.");
            var reason = (dto?.Reason ?? "").Trim().ToLowerInvariant();
            if (!ReportReasons.Contains(reason))
                return BadRequest("Pick a reason: spam, inappropriate, harassment, false_info or other.");
            var reported = await _dbContext.Users.FirstOrDefaultAsync(u => u.Id == id);
            if (reported == null)
                return NotFound("User not found.");

            var details = string.IsNullOrWhiteSpace(dto?.Details) ? null : dto.Details.Trim();
            if (details?.Length > 500) details = details[..500];

            var report = await _dbContext.UserReports
                .FirstOrDefaultAsync(r => r.ReportedUserId == id && r.ReporterId == user.Id);
            if (report == null)
            {
                _dbContext.UserReports.Add(new UserReport
                {
                    Id = Guid.NewGuid(),
                    ReportedUserId = id,
                    ReporterId = user.Id,
                    Reason = reason,
                    Details = details,
                });
            }
            else
            {
                report.Reason = reason;
                report.Details = details;
                report.Status = "open";
                report.CreatedAt = DateTime.UtcNow;
            }
            await _dbContext.SaveChangesAsync();

            _logger.LogWarning("Profile {UserId} reported ({Reason}).", id, reason);
            await _moderation.ReportedAsync("profile", reason, user.Id,
                string.IsNullOrWhiteSpace(reported.Bio) ? reported.Name : $"{reported.Name}: {reported.Bio}");
            return Ok(new { message = "Thanks, we'll take a look." });
        }

        /// <summary>Unblock someone.</summary>
        [EnableRateLimiting(RateLimits.Safety)]
        [HttpDelete("{id:guid}/block")]
        public async Task<IActionResult> Unblock(Guid id)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();
            _dbContext.UserBlocks.RemoveRange(
                _dbContext.UserBlocks.Where(b => b.BlockerId == user.Id && b.BlockedId == id));
            await _dbContext.SaveChangesAsync();
            return Ok(new { blocked = false });
        }

        /// <summary>The people you've blocked, most recent first.</summary>
        [HttpGet("me/blocked")]
        public async Task<IActionResult> GetBlocked()
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();
            var blocked = await _dbContext.UserBlocks
                .Where(b => b.BlockerId == user.Id)
                .OrderByDescending(b => b.CreatedAt)
                .Select(b => new { b.Blocked.Id, b.Blocked.Name, b.Blocked.PhotoUrl, BlockedAt = b.CreatedAt })
                .ToListAsync();
            return Ok(blocked);
        }

        [HttpGet("me")]
        public async Task<IActionResult> GetMe()
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            var tripIds = _dbContext.TripMembers
                .Where(m => m.UserId == user.Id)
                .Select(m => m.TripId)
                .Union(_dbContext.Trips.Where(t => t.UserId == user.Id).Select(t => t.Id));

            var statuses = await _dbContext.Trips
                .Where(t => tripIds.Contains(t.Id))
                .Select(t => t.Status)
                .ToListAsync();

            var destinations = await _dbContext.TripDestinations
                .Where(d => tripIds.Contains(d.TripId))
                .Select(d => d.GooglePlaceId)
                .Distinct()
                .CountAsync();

            var placesSaved = await _dbContext.TripPlaces
                .Where(p => tripIds.Contains(p.TripDestination.TripId))
                .CountAsync();

            var favourites = await _dbContext.Favourites.CountAsync(f => f.UserId == user.Id);
            var journals = await _dbContext.Journals.CountAsync(j => j.UserId == user.Id);

            // ── Traveller rank (see TravellerRanks) ──
            var rank = await RankCalculator.ForUserAsync(_dbContext, user.Id);

            return Ok(new
            {
                user.Id,
                user.Name,
                user.Email,
                user.PhotoUrl,
                user.CoverPhotoUrl,
                user.Bio,
                user.UpiId,
                user.CreatedAt,
                IsModerator = ModerationService.IsModerator(user),
                // The highest rank already celebrated (so it's shown once ever).
                user.CelebratedRank,
                Stats = new
                {
                    Trips = statuses.Count,
                    UpcomingTrips = statuses.Count(s => s == "planning" || s == "in_progress"),
                    CompletedTrips = statuses.Count(s => s == "completed"),
                    Destinations = destinations,
                    PlacesSaved = placesSaved,
                    Favourites = favourites,
                    Journals = journals
                },
                Rank = new
                {
                    rank.Level,
                    rank.Name,
                    rank.Points,
                    Counts = new
                    {
                        rank.TripsPlanned,
                        rank.TripsTaken,
                        rank.Cities,
                        rank.Stories,
                        rank.Likes,
                        rank.Places
                    },
                    Ladder = TravellerRanks.Ladder,
                    Earn = new
                    {
                        Story = TravellerRanks.StoryPoints,
                        TripTaken = TravellerRanks.TripTakenPoints,
                        TripPlanned = TravellerRanks.TripPlannedPoints,
                        City = TravellerRanks.CityPoints,
                        Like = TravellerRanks.LikePoints,
                        LikeCap = TravellerRanks.LikePointsCap,
                        Place = TravellerRanks.PlacePoints,
                        PlaceCap = TravellerRanks.PlacePointsCap
                    }
                }
            });
        }

        public const int MaxBioLength = 160;

        // ── Shown once per person (tips, rank celebrations) ──────────────────
        private const int MaxSeenTipsLength = 2000;

        private static HashSet<string> SeenTipSet(string? stored) =>
            new((stored ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        /// <summary>What's already been shown to you: tips and the highest rank celebrated.</summary>
        [HttpGet("me/seen")]
        public async Task<IActionResult> GetSeen()
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();
            return Ok(new { Tips = SeenTipSet(user.SeenTips).ToArray(), user.CelebratedRank });
        }

        /// <summary>
        /// Record things shown: tips are only ever added and the rank only goes
        /// up, so two phones can't undo each other.
        /// </summary>
        [HttpPost("me/seen")]
        public async Task<IActionResult> MarkSeen([FromBody] MarkSeenDto dto)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            var tips = SeenTipSet(user.SeenTips);
            foreach (var tip in dto?.Tips ?? Array.Empty<string>())
            {
                var id = (tip ?? "").Trim();
                // Tip ids are short names like "trip_invite".
                if (id.Length is > 0 and <= 60 && !id.Contains(','))
                    tips.Add(id);
            }
            var joined = string.Join(",", tips.OrderBy(t => t));
            if (joined.Length <= MaxSeenTipsLength)
                user.SeenTips = joined.Length == 0 ? null : joined;

            if (dto?.CelebratedRank is int level && level >= 0 && level <= 100
                && (user.CelebratedRank == null || level > user.CelebratedRank))
                user.CelebratedRank = level;

            await _dbContext.SaveChangesAsync();
            return Ok(new { Tips = SeenTipSet(user.SeenTips).ToArray(), user.CelebratedRank });
        }

        /// <summary>
        /// Set your bio (shown on your public profile). Empty clears it.
        /// Line breaks are kept, at most two in a row.
        /// </summary>
        [HttpPut("me/bio")]
        public async Task<IActionResult> UpdateBio([FromBody] UpdateBioDto dto)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            var bio = (dto?.Bio ?? "").Replace("\r\n", "\n").Trim();
            while (bio.Contains("\n\n\n"))
                bio = bio.Replace("\n\n\n", "\n\n");
            if (bio.Length > MaxBioLength)
                return BadRequest($"Bio must be {MaxBioLength} characters or fewer.");

            user.Bio = bio.Length == 0 ? null : bio;
            await _dbContext.SaveChangesAsync();
            return Ok(new { user.Bio });
        }

        /// <summary>
        /// Set your UPI ID (people on your trips can pay you back with it).
        /// Empty clears it.
        /// </summary>
        [HttpPut("me/upi")]
        public async Task<IActionResult> UpdateUpiId([FromBody] UpdateUpiIdDto dto)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            var upi = (dto?.UpiId ?? "").Trim().ToLowerInvariant();
            if (upi.Length > 0 && (upi.Length > MaxUpiIdLength || !UpiIdPattern.IsMatch(upi)))
                return BadRequest("That doesn't look like a UPI ID. It should look like name@bank.");

            user.UpiId = upi.Length == 0 ? null : upi;
            await _dbContext.SaveChangesAsync();
            return Ok(new { user.UpiId });
        }

        public const int MaxUpiIdLength = 100;
        private static readonly System.Text.RegularExpressions.Regex UpiIdPattern =
            new(@"^[a-z0-9._-]{2,}@[a-z][a-z0-9.-]{1,}$");

        /// <summary>
        /// Update the display name (shown to other travellers on shared trips).
        /// </summary>
        [HttpPut("me")]
        public async Task<IActionResult> UpdateMe([FromBody] UpdateProfileDto dto)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            var name = dto?.Name?.Trim();
            if (string.IsNullOrEmpty(name))
                return BadRequest("Name is required.");
            if (name.Length > MaxNameLength)
                return BadRequest($"Name must be {MaxNameLength} characters or fewer.");

            user.Name = name;
            await _dbContext.SaveChangesAsync();

            return Ok(new
            {
                user.Id,
                user.FirebaseId,
                user.Name,
                user.Email,
                user.PhotoUrl,
                user.Role,
                user.CreatedAt,
                user.IsActive
            });
        }

        private const long MaxPhotoBytes = 10 * 1024 * 1024;
        private static readonly string[] PhotoTypes = { "image/jpeg", "image/png", "image/webp", "image/heic", "image/heif" };

        /// <summary>
        /// Set the profile photo (one image, multipart field "file"). Replaces
        /// the previous one; shown on journals and shared trips.
        /// </summary>
        [EnableRateLimiting(RateLimits.Uploads)]
        [HttpPost("me/photo")]
        [RequestSizeLimit(MaxPhotoBytes + 1024 * 1024)]
        public async Task<IActionResult> UploadPhoto([FromForm] IFormFile file)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            if (file == null || file.Length == 0)
                return BadRequest("Choose a photo to upload.");
            if (file.Length > MaxPhotoBytes)
                return BadRequest("That photo is too large (10 MB max).");
            if (!string.IsNullOrEmpty(file.ContentType)
                && file.ContentType != "application/octet-stream"
                && !PhotoTypes.Contains(file.ContentType.ToLowerInvariant()))
                return BadRequest("Profile photos must be JPEG, PNG, WebP or HEIC images.");

            // One photo per user: clear the folder, then upload the new one.
            var folder = $"users/{user.Id}";
            try
            {
                await _cloudinaryService.DeleteFolderAsync(folder);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not clear old profile photo for user {UserId}.", user.Id);
            }

            string url;
            try
            {
                url = await _cloudinaryService.UploadImageAsync(file, folder);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Profile photo upload failed for user {UserId}.", user.Id);
                return StatusCode(502, "Couldn't upload the photo. Please try again.");
            }

            user.PhotoUrl = url;
            user.PhotoSource = "upload"; // their choice: Google never replaces it
            await _dbContext.SaveChangesAsync();
            return Ok(new { user.PhotoUrl });
        }

        /// <summary>Remove the profile photo (back to initials).</summary>
        [HttpDelete("me/photo")]
        public async Task<IActionResult> DeletePhoto()
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            // Removed on purpose: the Google photo isn't brought back at sign-in.
            user.PhotoSource = "removed";
            if (user.PhotoUrl != null)
            {
                user.PhotoUrl = null;
                await _dbContext.SaveChangesAsync();
                try
                {
                    await _cloudinaryService.DeleteFolderAsync($"users/{user.Id}");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not delete profile photo for user {UserId}.", user.Id);
                }
            }
            else
            {
                await _dbContext.SaveChangesAsync(); // still remember "removed"
            }
            return Ok(new { PhotoUrl = (string?)null });
        }

        /// <summary>
        /// Set the cover photo behind your profile header (one image, multipart
        /// field "file"). Replaces the previous one. Kept in "covers/{id}", not
        /// "users/{id}", since a new profile photo clears that whole folder.
        /// </summary>
        [EnableRateLimiting(RateLimits.Uploads)]
        [HttpPost("me/cover")]
        [RequestSizeLimit(MaxPhotoBytes + 1024 * 1024)]
        public async Task<IActionResult> UploadCover([FromForm] IFormFile file)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            if (file == null || file.Length == 0)
                return BadRequest("Choose a photo to upload.");
            if (file.Length > MaxPhotoBytes)
                return BadRequest("That photo is too large (10 MB max).");
            if (!string.IsNullOrEmpty(file.ContentType)
                && file.ContentType != "application/octet-stream"
                && !PhotoTypes.Contains(file.ContentType.ToLowerInvariant()))
                return BadRequest("Cover photos must be JPEG, PNG, WebP or HEIC images.");

            var folder = $"covers/{user.Id}";
            try
            {
                await _cloudinaryService.DeleteFolderAsync(folder);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not clear old cover photo for user {UserId}.", user.Id);
            }

            string url;
            try
            {
                url = await _cloudinaryService.UploadImageAsync(file, folder);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cover photo upload failed for user {UserId}.", user.Id);
                return StatusCode(502, "Couldn't upload the photo. Please try again.");
            }

            user.CoverPhotoUrl = url;
            await _dbContext.SaveChangesAsync();
            return Ok(new { user.CoverPhotoUrl });
        }

        /// <summary>Remove the cover photo (back to the drawn scene).</summary>
        [HttpDelete("me/cover")]
        public async Task<IActionResult> DeleteCover()
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            if (user.CoverPhotoUrl != null)
            {
                user.CoverPhotoUrl = null;
                await _dbContext.SaveChangesAsync();
                try
                {
                    await _cloudinaryService.DeleteFolderAsync($"covers/{user.Id}");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not delete cover photo for user {UserId}.", user.Id);
                }
            }
            return Ok(new { CoverPhotoUrl = (string?)null });
        }

        /// <summary>
        /// Permanently delete the signed-in user's account and data (required
        /// by the App Store and Google Play for apps with sign-up).
        ///
        /// Shared trips survive: a trip the user owns that has other members is
        /// handed to the longest-standing editor (or viewer if there are no
        /// editors). Trips only they are on are deleted. Their checklist items
        /// on surviving trips are credited to the trip's owner, expenses they
        /// paid stay (so totals add up) but show "Former traveller", and their
        /// journal likes and comments are removed. Favourites, journals and
        /// memberships go with the user row (cascade).
        ///
        /// All database changes happen in one transaction. Afterwards the
        /// Firebase login and the user's journal photos (Cloudinary) are
        /// deleted; failures there are logged and reported, not rolled back.
        ///
        /// The body may say why they're leaving ({ reason, note }, both
        /// optional). It's saved on its own, with nothing that identifies them.
        /// </summary>
        [HttpDelete("me")]
        public async Task<IActionResult> DeleteMe(
            [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] DeleteAccountDto? request)
        {
            var user = await GetCurrentUser();
            if (user == null)
                return Unauthorized();

            var userId = user.Id;
            var firebaseUid = user.FirebaseId;
            var journalIds = await _dbContext.Journals
                .Where(j => j.UserId == userId)
                .Select(j => j.Id)
                .ToListAsync();

            int tripsTransferred = 0, tripsDeleted = 0;

            await using (var tx = await _dbContext.Database.BeginTransactionAsync())
            {
                // 1. Trips the user owns: hand shared ones on, delete solo ones.
                var ownedTrips = await _dbContext.Trips
                    .Include(t => t.Members)
                    .Where(t => t.UserId == userId
                        || t.Members.Any(m => m.UserId == userId && m.Role == "owner"))
                    .ToListAsync();

                foreach (var trip in ownedTrips)
                {
                    var heir = trip.Members
                        .Where(m => m.UserId != userId)
                        .OrderBy(m => m.Role == "member" ? 0 : 1)
                        .ThenBy(m => m.JoinedAt)
                        .FirstOrDefault();

                    if (heir == null)
                    {
                        _dbContext.Trips.Remove(trip);
                        tripsDeleted++;
                    }
                    else
                    {
                        trip.UserId = heir.UserId;
                        heir.Role = "owner";
                        tripsTransferred++;
                    }
                }
                await _dbContext.SaveChangesAsync();

                // 2. Checklist items they created on trips that remain: credit
                //    them to the trip's (possibly new) owner.
                var checklistItems = await _dbContext.TripChecklistItems
                    .Include(c => c.Trip)
                    .Where(c => c.CreatedByUserId == userId)
                    .ToListAsync();
                foreach (var item in checklistItems)
                    item.CreatedByUserId = item.Trip.UserId;

                // 3. Expenses they paid on shared trips: keep, drop the name.
                var userIdText = userId.ToString();
                var expenses = await _dbContext.TripExpenses
                    .Where(e => e.PaidByMemberId == userIdText)
                    .ToListAsync();
                foreach (var expense in expenses)
                    expense.PaidByName = FormerTraveller;

                // 4. Their likes and comments on journals (no cascade from users;
                //    replies to their comments go with them).
                var touchedJournals = await _dbContext.JournalLikes.Where(l => l.UserId == userId).Select(l => l.JournalId)
                    .Union(_dbContext.JournalComments.Where(c => c.UserId == userId).Select(c => c.JournalId))
                    .ToListAsync();
                _dbContext.JournalLikes.RemoveRange(
                    _dbContext.JournalLikes.Where(l => l.UserId == userId));
                _dbContext.JournalComments.RemoveRange(
                    _dbContext.JournalComments.Where(c => c.UserId == userId));

                // Why they're leaving, if they said (a reason the app offers).
                var reason = request?.Reason?.Trim();
                if (!string.IsNullOrEmpty(reason) && AccountDeletionFeedback.Reasons.Contains(reason))
                {
                    var note = request!.Note?.Trim();
                    _dbContext.AccountDeletionFeedback.Add(new AccountDeletionFeedback
                    {
                        Reason = reason,
                        Note = string.IsNullOrEmpty(note) ? null : note.Length > 500 ? note[..500] : note,
                    });
                }

                // 5. The user. Favourites, journals and memberships cascade;
                //    invitations they used and checklist assignments set null.
                _dbContext.Users.Remove(user);
                await _dbContext.SaveChangesAsync();

                // Other people's stories they liked or commented on: recount.
                if (touchedJournals.Count > 0)
                {
                    await _dbContext.Journals
                        .Where(j => touchedJournals.Contains(j.Id))
                        .ExecuteUpdateAsync(set => set
                            .SetProperty(j => j.LikesCount, j => _dbContext.JournalLikes.Count(l => l.JournalId == j.Id))
                            .SetProperty(j => j.CommentsCount, j => _dbContext.JournalComments.Count(c => c.JournalId == j.Id)));
                }
                await tx.CommitAsync();
            }

            // 6. Outside the database: the Firebase login, then journal photos.
            var firebaseDeleted = true;
            try
            {
                await FirebaseAuth.DefaultInstance.DeleteUserAsync(firebaseUid);
            }
            catch (FirebaseAuthException ex) when (ex.AuthErrorCode == AuthErrorCode.UserNotFound)
            {
                // Already gone.
            }
            catch (Exception ex)
            {
                firebaseDeleted = false;
                _logger.LogError(ex, "Account {UserId} deleted, but removing Firebase user {FirebaseUid} failed.", userId, firebaseUid);
            }

            try
            {
                await _cloudinaryService.DeleteFolderAsync($"users/{userId}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete Cloudinary profile photo for user {UserId}.", userId);
            }

            try
            {
                await _cloudinaryService.DeleteFolderAsync($"covers/{userId}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete Cloudinary cover photo for user {UserId}.", userId);
            }

            try
            {
                // An agency account's logo (the profile itself went with the user).
                await _cloudinaryService.DeleteFolderAsync($"agencies/{userId}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete Cloudinary agency logo for user {UserId}.", userId);
            }

            foreach (var journalId in journalIds)
            {
                try
                {
                    await _cloudinaryService.DeleteFolderAsync($"journals/{journalId}");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not delete Cloudinary photos for journal {JournalId}.", journalId);
                }
            }

            _logger.LogInformation(
                "Account {UserId} deleted: {Transferred} trips handed on, {Deleted} trips deleted.",
                userId, tripsTransferred, tripsDeleted);

            return Ok(new
            {
                message = "Your account has been deleted.",
                tripsTransferred,
                tripsDeleted,
                firebaseDeleted
            });
        }

        private async Task<Models.User?> GetCurrentUser()
        {
            var firebaseUid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(firebaseUid))
                return null;

            return await _dbContext.Users.FirstOrDefaultAsync(u => u.FirebaseId == firebaseUid);
        }
    }

    public class UpdateProfileDto
    {
        public string? Name { get; set; }
    }

    public class ReportUserDto
    {
        public string Reason { get; set; } = "other";
        public string? Details { get; set; }
    }

    public class UpdateUpiIdDto
    {
        public string? UpiId { get; set; }
    }

    public class UpdateBioDto
    {
        public string? Bio { get; set; }
    }

    public class MarkSeenDto
    {
        /// <summary>Tip ids just shown (added to what's already seen).</summary>
        public string[]? Tips { get; set; }
        /// <summary>A rank just celebrated (kept only if higher).</summary>
        public int? CelebratedRank { get; set; }
    }

    /// <summary>Why someone is deleting their account; both optional.</summary>
    public class DeleteAccountDto
    {
        /// <summary>One of AccountDeletionFeedback.Reasons.</summary>
        public string? Reason { get; set; }
        /// <summary>Their own words (kept to 500 characters).</summary>
        public string? Note { get; set; }
    }
}
