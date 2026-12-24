using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TheWanderLustWebAPI.Middleware;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Moderation: who the moderators are, telling them about new reports, and
    /// removing reported content.
    ///
    /// Moderators are users whose Role is "Admin" (set it on their row in the
    /// Users table). Each new report sends them a push and a bell entry
    /// ("report"), which opens Reports in the app.
    /// </summary>
    public class ModerationService
    {
        public const string ModeratorRole = "Admin";

        private readonly AppDbContext _dbContext;
        private readonly NotificationSender _sender;
        private readonly CloudinaryService _cloudinary;
        private readonly ILogger<ModerationService> _logger;
        private readonly IMemoryCache _cache;

        public ModerationService(AppDbContext dbContext, NotificationSender sender, CloudinaryService cloudinary,
            ILogger<ModerationService> logger, IMemoryCache cache)
        {
            _cache = cache;
            _dbContext = dbContext;
            _sender = sender;
            _cloudinary = cloudinary;
            _logger = logger;
        }

        public static bool IsModerator(User? user) =>
            user != null && string.Equals(user.Role, ModeratorRole, StringComparison.OrdinalIgnoreCase);

        /// <summary>A new report: tell the moderators (never fails the request).</summary>
        /// <param name="what">"story", "comment", "profile" or "agency".</param>
        public async Task ReportedAsync(string what, string reason, Guid reporterId, string? snippet)
        {
            try
            {
                var moderators = await _dbContext.Users
                    .Where(u => u.Role.ToLower() == ModeratorRole.ToLower() && u.Id != reporterId)
                    .Select(u => u.Id)
                    .ToListAsync();
                if (moderators.Count == 0)
                {
                    _logger.LogWarning("A {What} was reported, but there are no moderators (Role = \"Admin\") to tell.", what);
                    return;
                }
                var label = reason.Replace('_', ' ');
                var article = what.StartsWith('a') ? "An" : "A";
                var body = string.IsNullOrWhiteSpace(snippet)
                    ? $"{article} {what} was reported ({label})."
                    : $"{article} {what} was reported ({label}): “{Shorten(snippet, 90)}”";
                await _sender.SendAsync(moderators, null, reporterId, "report", "New report", body);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Moderation: couldn't tell moderators about a report");
            }
        }

        /// <summary>
        /// A moderator verified an agency: tell its owner, on the agency side
        /// ("agency_verified", opens the agency profile). Never fails the request.
        /// </summary>
        public async Task AgencyVerifiedAsync(Guid ownerId, string name)
        {
            try
            {
                await _sender.SendAsync(new[] { ownerId }, null, null, NotificationKinds.AgencyVerified, Shorten(name, 60),
                    "Your agency is verified. Customers now see the verified tick on your trips.",
                    pushTitle: "Your agency is verified");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Moderation: couldn't tell {OwnerId} their agency is verified", ownerId);
            }
        }

        /// <summary>
        /// A new agency registered: tell the moderators, so a fake one is
        /// noticed early ("agency_new", opens Agencies to verify). Never fails the request.
        /// </summary>
        public async Task NewAgencyAsync(Guid ownerId, string name, string? city)
        {
            try
            {
                var moderators = await _dbContext.Users
                    .Where(u => u.Role.ToLower() == ModeratorRole.ToLower() && u.Id != ownerId)
                    .Select(u => u.Id)
                    .ToListAsync();
                if (moderators.Count == 0) return;
                var where = string.IsNullOrWhiteSpace(city) ? "" : $" ({Shorten(city, 40)})";
                await _sender.SendAsync(moderators, null, ownerId, "agency_new", "New agency",
                    $"“{Shorten(name, 60)}”{where} registered as an agency. Check and verify it.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Moderation: couldn't tell moderators about a new agency");
            }
        }

        /// <summary>
        /// A reported agency: remove its profile and logo (back to a personal
        /// account; its trips stay, without the agency) and close its reports.
        /// </summary>
        public async Task<bool> RemoveAgencyAsync(Guid userId)
        {
            var profile = await _dbContext.AgencyProfiles.FirstOrDefaultAsync(a => a.UserId == userId);
            await _dbContext.AgencyReports
                .Where(r => r.AgencyUserId == userId && r.Status == "open")
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, "resolved"));
            if (profile == null) return false;
            _dbContext.AgencyProfiles.Remove(profile);
            await _dbContext.SaveChangesAsync();
            try
            {
                await _cloudinary.DeleteFolderAsync($"agencies/{userId}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete the logo of removed agency {UserId}.", userId);
            }
            _logger.LogWarning("Moderation: agency of {UserId} removed.", userId);
            return true;
        }

        /// <summary>Delete a comment (its replies go too) and fix the story's comment count.</summary>
        public async Task<bool> RemoveCommentAsync(Guid commentId)
        {
            var comment = await _dbContext.JournalComments.FirstOrDefaultAsync(c => c.Id == commentId);
            if (comment == null) return false;
            var removed = 1 + await _dbContext.JournalComments.CountAsync(c => c.ParentCommentId == commentId);
            var journal = await _dbContext.Journals.FindAsync(comment.JournalId);
            if (journal != null)
                journal.CommentsCount = Math.Max(0, journal.CommentsCount - removed);
            _dbContext.JournalComments.Remove(comment);
            await _dbContext.SaveChangesAsync();
            return true;
        }

        /// <summary>A reported profile: clear their bio and cover photo, and close its reports.</summary>
        public async Task<bool> ClearBioAsync(Guid userId)
        {
            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null) return false;
            user.Bio = null;
            var hadCover = user.CoverPhotoUrl != null;
            user.CoverPhotoUrl = null;
            await _dbContext.UserReports
                .Where(r => r.ReportedUserId == userId && r.Status == "open")
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, "resolved"));
            await _dbContext.SaveChangesAsync();
            if (hadCover)
            {
                try
                {
                    await _cloudinary.DeleteFolderAsync($"covers/{userId}");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not delete cover photo for moderated user {UserId}.", userId);
                }
            }
            return true;
        }

        /// <summary>Delete a story and its photos.</summary>
        public async Task<bool> RemoveStoryAsync(Guid journalId)
        {
            var journal = await _dbContext.Journals.FirstOrDefaultAsync(j => j.Id == journalId);
            if (journal == null) return false;
            _dbContext.Journals.Remove(journal);
            await _dbContext.SaveChangesAsync();
            try
            {
                await _cloudinary.DeleteFolderAsync($"journals/{journalId}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete Cloudinary photos for removed journal {JournalId}.", journalId);
            }
            return true;
        }

        /// <summary>
        /// Suspend (active false) or restore an account. Suspended: every
        /// signed-in request is refused, their stories and comments are hidden
        /// from everyone, and their phones stop getting notifications.
        /// Moderators can't be suspended this way.
        /// </summary>
        /// <returns>null when done, else why not.</returns>
        public async Task<string?> SetActiveAsync(Guid userId, bool active)
        {
            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null) return "That account no longer exists.";
            if (!active && IsModerator(user)) return "Moderators can't be suspended.";
            user.IsActive = active;
            if (!active)
                await _dbContext.PushTokens.Where(t => t.UserId == userId).ExecuteDeleteAsync();
            await _dbContext.SaveChangesAsync();
            SuspendedAccountMiddleware.Forget(_cache, user.FirebaseId);
            _logger.LogWarning("Moderation: account {UserId} {Action}.", userId, active ? "restored" : "suspended");
            return null;
        }

        private static string Shorten(string s, int max)
        {
            var text = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
        }
    }
}
