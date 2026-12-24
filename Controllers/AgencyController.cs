#nullable enable
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;
using TheWanderLustWebAPI.Services;
using TheWanderLustWebAPI.Settings;

namespace TheWanderLustWebAPI.Controllers
{
    /// <summary>
    /// Agency accounts: the same login as everyone, plus a business profile
    /// (name, logo, phone, WhatsApp…) that turns it into an agency account.
    /// Its new trips are agency trips (Trip.IsAgencyTrip): branded, simpler,
    /// with the public link on, and customers can join from that link.
    /// </summary>
    [ApiController]
    [Authorize]
    public class AgencyController : ControllerBase
    {
        private const long MaxLogoBytes = 5 * 1024 * 1024;
        private static readonly HashSet<string> LogoTypes = new(StringComparer.OrdinalIgnoreCase)
            { "image/jpeg", "image/jpg", "image/png", "image/webp", "image/heic", "image/heif" };

        private readonly AppDbContext _dbContext;
        private readonly CloudinaryService _cloudinary;
        private readonly ILogger<AgencyController> _logger;
        private readonly ModerationService _moderation;

        public AgencyController(AppDbContext dbContext, CloudinaryService cloudinary, ILogger<AgencyController> logger,
            ModerationService moderation)
        {
            _dbContext = dbContext;
            _cloudinary = cloudinary;
            _logger = logger;
            _moderation = moderation;
        }

        // ── Your agency profile ──

        /// <summary>Your agency profile, or { agency: null } when this isn't an agency account.</summary>
        [HttpGet("api/users/me/agency")]
        public async Task<IActionResult> Get()
        {
            var userId = await CurrentUserId();
            if (userId == null) return Unauthorized();
            var profile = await _dbContext.AgencyProfiles.AsNoTracking().FirstOrDefaultAsync(a => a.UserId == userId);
            return Ok(new { agency = Card(profile, full: true) });
        }

        /// <summary>Make this an agency account, or update its details. Name required; the rest optional.</summary>
        [HttpPut("api/users/me/agency")]
        public async Task<IActionResult> Save([FromBody] AgencyProfileDto dto)
        {
            var userId = await CurrentUserId();
            if (userId == null) return Unauthorized();

            var name = Clean(dto?.Name, 80);
            if (string.IsNullOrEmpty(name)) return BadRequest("Add your agency's name.");

            var whatsApp = Digits(dto!.WhatsApp);
            if (whatsApp != null && (whatsApp.Length < 10 || whatsApp.Length > 15))
                return BadRequest("Enter the WhatsApp number with country code, like +91 98765 43210.");
            // A 10-digit Indian number without the country code: add it.
            if (whatsApp != null && whatsApp.Length == 10) whatsApp = "91" + whatsApp;

            var phone = Clean(dto.Phone, 30);
            if (phone != null && Digits(phone) is not { Length: >= 6 })
                return BadRequest("That phone number doesn't look right.");

            var email = Clean(dto.Email, 120);
            if (email != null && !Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
                return BadRequest("That email address doesn't look right.");

            var website = Clean(dto.Website, 200);
            if (website != null)
            {
                if (!website.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    && !website.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    website = "https://" + website;
                if (!Uri.TryCreate(website, UriKind.Absolute, out var uri) || !uri.Host.Contains('.'))
                    return BadRequest("That website address doesn't look right.");
            }

            var profile = await _dbContext.AgencyProfiles.FirstOrDefaultAsync(a => a.UserId == userId);
            var isNew = profile == null;
            if (profile == null)
            {
                profile = new AgencyProfile { UserId = userId.Value, CreatedAt = DateTime.UtcNow };
                _dbContext.AgencyProfiles.Add(profile);
            }
            // Verified for a name and number: a new one needs checking again.
            if (profile.VerifiedAt != null && (profile.Name != name || Digits(profile.Phone) != Digits(phone)))
                profile.VerifiedAt = null;
            profile.Name = name;
            profile.Phone = phone;
            profile.WhatsApp = whatsApp;
            profile.Email = email;
            profile.Website = website;
            profile.City = Clean(dto.City, 80);
            profile.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();
            // Moderators hear about every new agency, to catch fakes early.
            if (isNew) await _moderation.NewAgencyAsync(userId.Value, profile.Name, profile.City);
            return Ok(new { agency = Card(profile, full: true) });
        }

        /// <summary>
        /// Back to a personal account. Trips stay as they are, but no longer
        /// show the agency (there's no profile to show).
        /// </summary>
        [HttpDelete("api/users/me/agency")]
        public async Task<IActionResult> Delete()
        {
            var userId = await CurrentUserId();
            if (userId == null) return Unauthorized();
            var profile = await _dbContext.AgencyProfiles.FirstOrDefaultAsync(a => a.UserId == userId);
            if (profile != null)
            {
                _dbContext.AgencyProfiles.Remove(profile);
                await _dbContext.SaveChangesAsync();
                await DeleteLogoFolder(userId.Value);
            }
            return Ok(new { agency = (object?)null });
        }

        /// <summary>Upload the agency's logo (multipart "file"). Replaces the old one.</summary>
        [HttpPost("api/users/me/agency/logo")]
        [EnableRateLimiting(RateLimits.Uploads)]
        [RequestSizeLimit(MaxLogoBytes + 1024 * 1024)]
        public async Task<IActionResult> UploadLogo([FromForm] IFormFile file)
        {
            var userId = await CurrentUserId();
            if (userId == null) return Unauthorized();
            var profile = await _dbContext.AgencyProfiles.FirstOrDefaultAsync(a => a.UserId == userId);
            if (profile == null) return BadRequest("Save your agency's details first.");

            if (file == null || file.Length == 0) return BadRequest("Choose a logo to upload.");
            if (file.Length > MaxLogoBytes) return BadRequest("That image is too large (5 MB max).");
            if (!string.IsNullOrEmpty(file.ContentType) && file.ContentType != "application/octet-stream"
                && !LogoTypes.Contains(file.ContentType))
                return BadRequest("Logos must be JPEG, PNG, WebP or HEIC images.");

            await DeleteLogoFolder(userId.Value);
            try
            {
                profile.LogoUrl = await _cloudinary.UploadImageAsync(file, LogoFolder(userId.Value));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Agency logo upload failed for {UserId}", userId);
                return StatusCode(502, "Couldn't upload the logo. Please try again.");
            }
            profile.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();
            return Ok(new { agency = Card(profile, full: true) });
        }

        [HttpDelete("api/users/me/agency/logo")]
        public async Task<IActionResult> DeleteLogo()
        {
            var userId = await CurrentUserId();
            if (userId == null) return Unauthorized();
            var profile = await _dbContext.AgencyProfiles.FirstOrDefaultAsync(a => a.UserId == userId);
            if (profile == null) return Ok(new { agency = (object?)null });
            profile.LogoUrl = null;
            profile.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();
            await DeleteLogoFolder(userId.Value);
            return Ok(new { agency = Card(profile, full: true) });
        }

        // ── A trip: agency trip or not ──

        /// <summary>
        /// Switch a trip to an agency trip (needs an agency account) or back.
        /// Turning it on also turns on its public link, to send to customers.
        /// Owner only. Returns { isAgencyTrip, publicLinkId }.
        /// </summary>
        [HttpPut("api/trips/{tripId}/agency")]
        public async Task<IActionResult> SetAgencyTrip(Guid tripId, [FromBody] SetAgencyTripDto dto)
        {
            var userId = await CurrentUserId();
            if (userId == null) return Unauthorized();
            var role = await _dbContext.TripMembers.Where(m => m.TripId == tripId && m.UserId == userId)
                .Select(m => m.Role).FirstOrDefaultAsync();
            if (role == null) return NotFound("Trip not found.");
            if (role != "owner") return Forbid();

            var trip = await _dbContext.Trips.FirstAsync(t => t.Id == tripId);
            if (dto.IsAgencyTrip && !await _dbContext.AgencyProfiles.AnyAsync(a => a.UserId == userId))
                return BadRequest("Set up your agency profile first (Profile → Travel agency).");

            trip.IsAgencyTrip = dto.IsAgencyTrip;
            if (trip.IsAgencyTrip && trip.PublicShareId == null) trip.PublicShareId = Guid.NewGuid();
            trip.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();
            return Ok(new { trip.IsAgencyTrip, publicLinkId = trip.PublicShareId });
        }

        // ── Reporting an agency (anyone signed in, from its card on a trip) ──

        private static readonly HashSet<string> AgencyReportReasons = new() { "fake", "impersonation", "scam", "other" };

        /// <summary>
        /// Report the agency on a trip: { tripId or shareId, reason, details }.
        /// The trip's owner is the agency. Moderators are told (Reports).
        /// </summary>
        [HttpPost("api/agencies/report")]
        [EnableRateLimiting(RateLimits.Safety)]
        public async Task<IActionResult> Report([FromBody] ReportAgencyDto dto)
        {
            var userId = await CurrentUserId();
            if (userId == null) return Unauthorized();
            var reason = (dto?.Reason ?? "").Trim().ToLowerInvariant();
            if (!AgencyReportReasons.Contains(reason))
                return BadRequest("Pick a reason: fake, impersonation, scam or other.");

            var trip = dto!.TripId is Guid tripId
                ? await _dbContext.Trips.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tripId)
                : dto.ShareId is Guid shareId
                    ? await _dbContext.Trips.AsNoTracking().FirstOrDefaultAsync(t => t.PublicShareId == shareId)
                    : null;
            if (trip == null) return NotFound("Trip not found.");
            var agency = await ForTripAsync(_dbContext, trip);
            if (agency == null) return NotFound("This trip has no agency.");
            if (agency.UserId == userId) return BadRequest("You can't report your own agency.");

            var details = string.IsNullOrWhiteSpace(dto.Details) ? null : dto.Details.Trim();
            if (details?.Length > 500) details = details[..500];

            var report = await _dbContext.AgencyReports
                .FirstOrDefaultAsync(r => r.AgencyUserId == agency.UserId && r.ReporterId == userId);
            if (report == null)
            {
                _dbContext.AgencyReports.Add(new AgencyReport
                {
                    Id = Guid.NewGuid(),
                    AgencyUserId = agency.UserId,
                    ReporterId = userId.Value,
                    Reason = reason,
                    Details = details,
                    TripId = trip.Id,
                });
            }
            else
            {
                report.Reason = reason;
                report.Details = details;
                report.TripId = trip.Id;
                report.Status = "open";
                report.CreatedAt = DateTime.UtcNow;
            }
            await _dbContext.SaveChangesAsync();

            _logger.LogWarning("Agency {AgencyUserId} reported ({Reason}).", agency.UserId, reason);
            await _moderation.ReportedAsync("agency", reason, userId.Value, agency.Name);
            return Ok(new { message = "Thanks, we'll take a look." });
        }

        public record ReportAgencyDto(Guid? TripId, Guid? ShareId, string? Reason, string? Details);

        public record AgencyProfileDto(string? Name, string? Phone, string? WhatsApp, string? Email, string? Website, string? City);
        public record SetAgencyTripDto(bool IsAgencyTrip);

        // ── Shared with other controllers ──

        /// <summary>
        /// The agency as shown on its trips (public page, trip screen), or null.
        /// full: also the dates, for its owner's settings.
        /// </summary>
        internal static object? Card(AgencyProfile? a, bool full = false) => a == null ? null : full
            ? new { a.Name, a.LogoUrl, a.Phone, a.WhatsApp, a.Email, a.Website, a.City, Verified = a.VerifiedAt != null, a.CreatedAt, a.UpdatedAt }
            : new { a.Name, a.LogoUrl, a.Phone, a.WhatsApp, a.Email, a.Website, a.City, Verified = a.VerifiedAt != null };

        // ── Verifying agencies (moderators: Role = "Admin") ──

        /// <summary>Every agency, newest first, for moderators to verify.</summary>
        [HttpGet("api/agencies")]
        public async Task<IActionResult> List()
        {
            if (!await IsModerator()) return Forbid();
            var list = await _dbContext.AgencyProfiles.AsNoTracking()
                .OrderByDescending(a => a.CreatedAt)
                .Select(a => new
                {
                    a.UserId,
                    a.Name,
                    a.LogoUrl,
                    a.City,
                    a.Phone,
                    a.WhatsApp,
                    a.Email,
                    a.Website,
                    Verified = a.VerifiedAt != null,
                    a.VerifiedAt,
                    a.CreatedAt,
                    OwnerName = a.User.Name,
                    OwnerEmail = a.User.Email,
                })
                .ToListAsync();
            return Ok(list);
        }

        /// <summary>Mark an agency verified (or not). { verified }</summary>
        [HttpPut("api/agencies/{userId:guid}/verified")]
        public async Task<IActionResult> SetVerified(Guid userId, [FromBody] VerifyAgencyDto dto)
        {
            if (!await IsModerator()) return Forbid();
            var profile = await _dbContext.AgencyProfiles.FirstOrDefaultAsync(a => a.UserId == userId);
            if (profile == null) return NotFound();
            var newlyVerified = dto.Verified && profile.VerifiedAt == null;
            profile.VerifiedAt = dto.Verified ? (profile.VerifiedAt ?? DateTime.UtcNow) : null;
            await _dbContext.SaveChangesAsync();
            // Only the first time (not when it's set again, or taken away).
            if (newlyVerified)
                await _moderation.AgencyVerifiedAsync(profile.UserId, profile.Name);
            return Ok(new { verified = profile.VerifiedAt != null, profile.VerifiedAt });
        }

        public class VerifyAgencyDto { public bool Verified { get; set; } }

        private async Task<bool> IsModerator()
        {
            var firebaseUid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(firebaseUid)) return false;
            var user = await _dbContext.Users.AsNoTracking().FirstOrDefaultAsync(u => u.FirebaseId == firebaseUid);
            return ModerationService.IsModerator(user);
        }

        /// <summary>The agency to show on a trip: its owner's, if it's an agency trip.</summary>
        internal static async Task<AgencyProfile?> ForTripAsync(AppDbContext db, Trip trip, CancellationToken ct = default) =>
            trip.IsAgencyTrip
                ? await db.AgencyProfiles.AsNoTracking().FirstOrDefaultAsync(a => a.UserId == trip.UserId, ct)
                : null;

        private static string LogoFolder(Guid userId) => $"agencies/{userId}";

        private async Task DeleteLogoFolder(Guid userId)
        {
            try { await _cloudinary.DeleteFolderAsync(LogoFolder(userId)); }
            catch (Exception ex) { _logger.LogWarning(ex, "Couldn't clear the agency logo folder for {UserId}", userId); }
        }

        private static string? Clean(string? s, int max)
        {
            var t = (s ?? "").Trim();
            if (t.Length == 0) return null;
            return t.Length > max ? t[..max] : t;
        }

        private static string? Digits(string? s)
        {
            var d = new string((s ?? "").Where(char.IsDigit).ToArray());
            return d.Length == 0 ? null : d;
        }

        private async Task<Guid?> CurrentUserId()
        {
            var uid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(uid)) return null;
            return await _dbContext.Users.Where(u => u.FirebaseId == uid).Select(u => (Guid?)u.Id).FirstOrDefaultAsync();
        }
    }
}
