#nullable enable
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;
using TheWanderLustWebAPI.Services;
using TheWanderLustWebAPI.Settings;

namespace TheWanderLustWebAPI.Controllers
{
    /// <summary>
    /// A trip's public link, wayraa.com/t/&lt;id&gt;: anyone with it sees the
    /// plan (stops, days, stays, map, weather) without signing in, like a PDF
    /// but always up to date. Off until the owner turns it on; the owner can
    /// replace it (the old link stops working) or turn it off.
    ///
    /// Shown: name, description, dates, cover, stops, the day-by-day plan and
    /// the stays' names and dates. Never shown: people, budget and expenses,
    /// checklist, polls, announcements, booking links and confirmation codes.
    /// </summary>
    [ApiController]
    public class PublicTripsController : ControllerBase
    {
        private const int RefreshPerTrip = 20;
        private static readonly TimeSpan ShellFor = TimeSpan.FromMinutes(2);

        private readonly AppDbContext _dbContext;
        private readonly PlaceCoordinates _coordinates;
        private readonly WeatherService _weather;
        private readonly IHttpClientFactory _http;
        private readonly IMemoryCache _cache;
        private readonly IConfiguration _config;
        private readonly ILogger<PublicTripsController> _logger;
        private readonly TripNotifier _notifier;

        public PublicTripsController(AppDbContext dbContext, PlaceCoordinates coordinates, WeatherService weather,
            IHttpClientFactory http, IMemoryCache cache, IConfiguration config, ILogger<PublicTripsController> logger,
            TripNotifier notifier)
        {
            _dbContext = dbContext;
            _coordinates = coordinates;
            _weather = weather;
            _http = http;
            _cache = cache;
            _config = config;
            _logger = logger;
            _notifier = notifier;
        }

        // ── The owner's controls (signed in) ──

        /// <summary>{ id } of the trip's public link, or { id: null } when it's off. Owner and editors.</summary>
        [HttpGet("api/trips/{tripId}/public-link")]
        [Authorize]
        public async Task<IActionResult> GetLink(Guid tripId)
        {
            var (trip, role) = await TripAndRole(tripId);
            if (trip == null) return NotFound("Trip not found.");
            if (role != "owner" && role != "member") return Forbid();
            return Ok(new { id = trip.PublicShareId });
        }

        /// <summary>Turn the public link on, or replace it with a new one (the old one stops working). Owner only.</summary>
        [HttpPost("api/trips/{tripId}/public-link")]
        [Authorize]
        public async Task<IActionResult> CreateLink(Guid tripId)
        {
            var (trip, role) = await TripAndRole(tripId);
            if (trip == null) return NotFound("Trip not found.");
            if (role != "owner") return Forbid();
            trip.PublicShareId = Guid.NewGuid();
            await _dbContext.SaveChangesAsync();
            return Ok(new { id = trip.PublicShareId });
        }

        /// <summary>Turn the public link off. Owner only.</summary>
        [HttpDelete("api/trips/{tripId}/public-link")]
        [Authorize]
        public async Task<IActionResult> DeleteLink(Guid tripId)
        {
            var (trip, role) = await TripAndRole(tripId);
            if (trip == null) return NotFound("Trip not found.");
            if (role != "owner") return Forbid();
            trip.PublicShareId = null;
            await _dbContext.SaveChangesAsync();
            return Ok(new { id = (Guid?)null });
        }

        // ── What anyone with the link gets ──

        /// <summary>The trip as the public page shows it. 404 when the link is off or was replaced.</summary>
        [HttpGet("api/public/trips/{shareId}")]
        [AllowAnonymous]
        [EnableRateLimiting(RateLimits.Google)]
        public async Task<IActionResult> Get(Guid shareId, CancellationToken ct)
        {
            var trip = await _dbContext.Trips
                .Include(t => t.Destinations).ThenInclude(d => d.Places)
                .FirstOrDefaultAsync(t => t.PublicShareId == shareId, ct);
            if (trip == null) return NotFound(GoneMessage);

            var items = await _dbContext.ItineraryItems
                .Where(i => i.TripId == trip.Id)
                .OrderBy(i => i.ScheduledDate).ThenBy(i => i.SortOrder).ThenBy(i => i.StartTime)
                .ToListAsync(ct);

            // Only the places the plan uses (itinerary and stays), not every saved idea.
            var usedIds = items.Where(i => i.TripPlaceId != null).Select(i => i.TripPlaceId!.Value).ToHashSet();
            var places = trip.Destinations.SelectMany(d => d.Places)
                .Where(p => usedIds.Contains(p.Id) || p.Category == "stay")
                .ToDictionary(p => p.Id);

            await _coordinates.RefreshAsync(
                trip.Destinations.Cast<IPlaceCoordinates>().Concat(places.Values), RefreshPerTrip, ct);

            var stops = trip.Destinations.OrderBy(d => d.Order).ThenBy(d => d.CreatedAt).ToList();
            object? Place(TripPlace? p) => p == null ? null : new
            {
                p.Id,
                PlaceId = p.IsCustom ? null : p.PlaceId,
                p.PlaceName,
                PhotoUrl = p.IsCustom ? null : PlacePhotoLinks.ForPlace(Request, p.PlaceId),
                p.Category,
                p.Latitude,
                p.Longitude,
                p.IsCustom,
            };

            var agency = await AgencyController.ForTripAsync(_dbContext, trip, ct);
            var idea = trip.IsReadyMade ? TripIdea.Parse(trip.IdeaJson) : null;

            return Ok(new
            {
                trip.Name,
                trip.Description,
                trip.IsAgencyTrip,
                // A trip idea (ready-made): the page shows "Day 1", "Day 2", not its dates.
                trip.IsReadyMade,
                // Trip ideas: photos, best time, pace, travel between stops, each day's title and photo.
                Idea = idea,
                // Trip ideas: their page on the website, wayraa.com/trips/<slug>.
                Slug = trip.IsReadyMade ? TripIdeaSlug.For(trip.Name) : null,
                // Trip ideas: "Use this plan" from their page (api/public/trips/{shareId}/use).
                ShareId = trip.IsReadyMade ? trip.PublicShareId : null,
                // The agency that made it (agency trips): header and contact buttons.
                Agency = AgencyController.Card(agency),
                // Agency trips: customers can join from here for live updates.
                CanJoin = trip.IsAgencyTrip,
                // Agency trips: price, inclusions, pickup, contacts, terms.
                Package = trip.IsAgencyTrip ? TripPackage.Parse(trip.PackageJson) : null,
                trip.StartDate,
                trip.EndDate,
                // Trip ideas: our own photo (free), not the stop's Google one.
                CoverPhotoUrl = idea?.Photos.FirstOrDefault()?.Url ?? PlacePhotoLinks.Cover(Request, trip),
                PrimaryDestinationId = (trip.Destinations.FirstOrDefault(d => d.Id == trip.PrimaryDestinationId) ?? stops.FirstOrDefault())?.Id,
                Destinations = stops.Select(d => new
                {
                    d.Id,
                    d.GooglePlaceId,
                    d.Name,
                    d.Latitude,
                    d.Longitude,
                    PhotoUrl = PlacePhotoLinks.ForPlace(Request, d.GooglePlaceId),
                    d.StartDate,
                    d.EndDate,
                    Stays = d.Places.Where(p => p.Category == "stay").OrderBy(p => p.CheckIn).Select(p => new
                    {
                        p.Id,
                        PlaceId = p.IsCustom ? null : p.PlaceId,
                        p.PlaceName,
                        PhotoUrl = p.IsCustom ? null : PlacePhotoLinks.ForPlace(Request, p.PlaceId),
                        p.Latitude,
                        p.Longitude,
                        p.IsCustom,
                        p.CheckIn,
                        p.CheckOut,
                        p.CheckInTime,
                        p.CheckOutTime,
                    }),
                }),
                Itinerary = items.Select(i => new
                {
                    i.Id,
                    i.DestinationId,
                    i.Title,
                    i.Category,
                    i.ScheduledDate,
                    i.StartTime,
                    i.EndTime,
                    i.Notes,
                    i.Slot,
                    i.StayRole,
                    Place = Place(i.TripPlaceId is Guid id && places.TryGetValue(id, out var p) ? p : null),
                }),
            });
        }

        /// <summary>
        /// A trip idea by its web address (wayraa.com/trips/&lt;slug&gt;): the
        /// same as its public link gives. 404 for anything that isn't one.
        /// </summary>
        [HttpGet("api/public/trip-ideas/{slug}")]
        [AllowAnonymous]
        [EnableRateLimiting(RateLimits.Google)]
        public async Task<IActionResult> GetIdea(string slug, CancellationToken ct)
        {
            var ideas = await TripIdeaLinksAsync(_dbContext, _cache, ct);
            var match = ideas.FirstOrDefault(i => i.Slug == slug.ToLowerInvariant());
            if (match == null) return NotFound("There's no trip idea here.");
            return await Get(match.ShareId, ct);
        }

        /// <summary>Every trip idea's slug, share id and last change (a few, cached briefly).</summary>
        internal static async Task<List<TripIdeaLink>> TripIdeaLinksAsync(AppDbContext db, IMemoryCache cache, CancellationToken ct)
        {
            if (cache.TryGetValue(IdeaLinksCacheKey, out List<TripIdeaLink>? links) && links != null) return links;
            var rows = await db.Trips.AsNoTracking()
                .Where(t => t.IsReadyMade && t.PublicShareId != null)
                .OrderBy(t => t.CreatedAt)
                .Select(t => new { t.Name, ShareId = t.PublicShareId!.Value, t.UpdatedAt })
                .ToListAsync(ct);
            links = rows
                .Select(r => new TripIdeaLink(TripIdeaSlug.For(r.Name), r.ShareId, r.UpdatedAt))
                .Where(l => l.Slug.Length > 0)
                // Two ideas with the same name: the first keeps the address.
                .GroupBy(l => l.Slug).Select(g => g.First())
                .ToList();
            cache.Set(IdeaLinksCacheKey, links, TimeSpan.FromMinutes(5));
            return links;
        }

        internal const string IdeaLinksCacheKey = "trip-ideas:links";

        internal record TripIdeaLink(string Slug, Guid ShareId, DateTime UpdatedAt);

        /// <summary>
        /// Signed in: { tripId } if you're on this trip (the app then opens it),
        /// else { tripId: null }.
        /// </summary>
        [HttpGet("api/public/trips/{shareId}/me")]
        [Authorize]
        public async Task<IActionResult> Me(Guid shareId, CancellationToken ct)
        {
            var userId = await SignedInUserId(ct);
            if (userId == null) return Unauthorized();
            var tripId = await _dbContext.Trips.Where(t => t.PublicShareId == shareId)
                .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);
            if (tripId == null) return NotFound(GoneMessage);
            var member = await _dbContext.TripMembers.AnyAsync(m => m.TripId == tripId && m.UserId == userId, ct);
            return Ok(new { tripId = member ? tripId : null });
        }

        /// <summary>
        /// "Get live updates": join an agency trip from its public link, as a
        /// viewer (announcements, trip essentials, the plan in the app).
        /// Returns { tripId, alreadyMember }. Only agency trips: a friends'
        /// trip shared as a page isn't open to anyone who has the link.
        /// </summary>
        [HttpPost("api/public/trips/{shareId}/join")]
        [Authorize]
        public async Task<IActionResult> Join(Guid shareId, CancellationToken ct)
        {
            var userId = await SignedInUserId(ct);
            if (userId == null) return Unauthorized();
            var trip = await _dbContext.Trips.Include(t => t.Members)
                .FirstOrDefaultAsync(t => t.PublicShareId == shareId, ct);
            if (trip == null) return NotFound(GoneMessage);
            if (trip.Members.Any(m => m.UserId == userId))
                return Ok(new { tripId = trip.Id, alreadyMember = true });
            if (!trip.IsAgencyTrip)
                return BadRequest("Ask the person who sent this link to invite you to the trip.");
            if (trip.Members.Count >= MaxAgencyMembers)
                return BadRequest($"This trip is full (up to {MaxAgencyMembers} people).");

            _dbContext.TripMembers.Add(new TripMember
            {
                Id = Guid.NewGuid(),
                TripId = trip.Id,
                UserId = userId.Value,
                Role = "viewer",
                JoinedAt = DateTime.UtcNow,
            });
            await _dbContext.SaveChangesAsync(ct);
            // The agency hears about it (grouped with others joining around then).
            await _notifier.QueueCustomerJoinedAsync(trip.Id, userId.Value);
            return Ok(new { tripId = trip.Id, alreadyMember = false });
        }

        /// <summary>Most people on an agency trip (a coach tour can be big), agency included.</summary>
        private const int MaxAgencyMembers = 80;

        private async Task<Guid?> SignedInUserId(CancellationToken ct)
        {
            var uid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(uid)) return null;
            return await _dbContext.Users.Where(u => u.FirebaseId == uid).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
        }

        /// <summary>The day cards' weather, as for members (TripWeatherController).</summary>
        [HttpGet("api/public/trips/{shareId}/weather")]
        [AllowAnonymous]
        [EnableRateLimiting(RateLimits.Google)]
        public async Task<IActionResult> Weather(Guid shareId, CancellationToken ct)
        {
            var tripId = await _dbContext.Trips.Where(t => t.PublicShareId == shareId)
                .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);
            if (tripId == null) return NotFound(GoneMessage);
            return Ok(new { destinations = await TripWeatherController.ForTripAsync(_dbContext, _weather, tripId.Value, ct) });
        }

        /// <summary>
        /// wayraa.com/t/&lt;id&gt; itself (the website forwards it here): the
        /// website's page with this trip's name, dates and photo in its link
        /// preview tags, since WhatsApp and the like don't run the page's
        /// JavaScript. The browser then shows the page as usual.
        /// </summary>
        [HttpGet("t/{shareId}")]
        [AllowAnonymous]
        public async Task<IActionResult> Page(string shareId, CancellationToken ct)
        {
            var shell = await SiteShell(ct);
            if (shell == null)
                return StatusCode(503, "Wayraa is busy. Please try again in a minute.");

            var trip = Guid.TryParse(shareId, out var id)
                ? await _dbContext.Trips.Include(t => t.Destinations).AsNoTracking()
                    .FirstOrDefaultAsync(t => t.PublicShareId == id, ct)
                : null;

            var site = SiteUrl;
            string title, description, image;
            if (trip == null)
            {
                title = "Trip not found · Wayraa";
                description = "This trip link was turned off or replaced. Ask whoever sent it for the new link.";
                image = $"{site}/assets/images/og/wayraa-og.jpg";
            }
            else
            {
                var stops = trip.Destinations.OrderBy(d => d.Order).ThenBy(d => d.CreatedAt).Select(d => d.Name).ToList();
                var parts = new List<string>();
                if (TripLength(trip) is string length) parts.Add(length);
                if (stops.Count > 0) parts.Add(string.Join(" → ", stops.Take(4)) + (stops.Count > 4 ? " …" : ""));
                if (DateRange(trip) is string dates) parts.Add(dates);
                var agency = await AgencyController.ForTripAsync(_dbContext, trip, ct);
                title = agency != null ? $"{trip.Name} · {agency.Name}" : $"{trip.Name} · Wayraa";
                description = (parts.Count > 0 ? string.Join(" · ", parts) + ". " : "")
                    + (agency != null ? $"Your trip plan from {agency.Name}: days, stays and map." : "See the day-by-day plan, stays and map.");
                image = trip.CoverPhotoUrl != null && PlacePhotoLinks.ForStoring(trip.CoverPhotoUrl) != null
                    ? trip.CoverPhotoUrl
                    : PlacePhotoLinks.MainStopId(trip) is string placeId
                        ? $"{ApiBaseUrl}/api/Destinations/place-photo?placeId={Uri.EscapeDataString(placeId)}&maxWidth=800"
                        : $"{site}/assets/images/og/wayraa-og.jpg";
            }

            var html = WithPreview(shell, title, description, image, $"{site}/t/{WebUtility.UrlEncode(shareId)}");
            Response.Headers.CacheControl = "no-cache";
            return Content(html, "text/html; charset=utf-8");
        }

        // ── Helpers ──

        private const string GoneMessage = "This trip link was turned off or replaced. Ask whoever sent it for the new link.";

        private string SiteUrl => (_config["PublicLinks:SiteUrl"] ?? "https://wayraa.com").TrimEnd('/');

        /// <summary>This API's own address, for preview images (the request may arrive through wayraa.com).</summary>
        private string ApiBaseUrl => (_config["PublicLinks:ApiUrl"] ?? PlacePhotoLinks.BaseUrl(Request)).TrimEnd('/');

        /// <summary>The website's page for browser-only routes (index.csr.html), kept two minutes (a website deploy replaces its script files).</summary>
        private Task<string?> SiteShell(CancellationToken ct) => LoadSiteShell(_http, _cache, SiteUrl, _logger, ct);

        /// <summary>The website's empty page (index.csr.html), cached briefly; null when it can't be fetched.</summary>
        internal static async Task<string?> LoadSiteShell(IHttpClientFactory http, IMemoryCache cache, string siteUrl, ILogger logger, CancellationToken ct)
        {
            if (cache.TryGetValue("public-trip:shell", out string? cached)) return cached;
            try
            {
                var client = http.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(10);
                var html = await client.GetStringAsync($"{siteUrl}/index.csr.html", ct);
                cache.Set("public-trip:shell", html, ShellFor);
                return html;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Couldn't load the website's page");
                return null;
            }
        }

        /// <summary>The page with its title, description and link preview tags set for this trip.</summary>
        /// <param name="index">Let search engines index it (public stories); else noindex.</param>
        /// <param name="type">og:type: "website", or "article" for stories.</param>
        /// <param name="head">Extra tags for the head (structured data).</param>
        /// <param name="body">What the page says, inside app-root, for search engines; the app replaces it when it starts.</param>
        internal static string WithPreview(string html, string title, string description, string image, string url,
            bool index = false, string type = "website", string? head = null, string? body = null)
        {
            string E(string s) => WebUtility.HtmlEncode(s);
            string Meta(string html, string attr, string key, string value)
            {
                var tag = new Regex($@"<meta\s+{attr}=""{Regex.Escape(key)}""\s+content=""[^""]*""\s*/?>", RegexOptions.IgnoreCase);
                var fresh = $@"<meta {attr}=""{key}"" content=""{E(value)}"">";
                return tag.IsMatch(html) ? tag.Replace(html, fresh, 1) : html.Replace("</head>", fresh + "\n</head>");
            }

            html = new Regex(@"<title>[^<]*</title>", RegexOptions.IgnoreCase).Replace(html, $"<title>{E(title)}</title>", 1);
            html = Meta(html, "name", "description", description);
            html = Meta(html, "name", "robots", index ? "index, follow" : "noindex, nofollow");
            html = Meta(html, "property", "og:type", type);
            html = Meta(html, "property", "og:title", title);
            html = Meta(html, "property", "og:description", description);
            html = Meta(html, "property", "og:url", url);
            html = Meta(html, "property", "og:image", image);
            html = Meta(html, "property", "og:image:alt", title);
            html = Meta(html, "name", "twitter:card", "summary_large_image");
            html = Meta(html, "name", "twitter:title", title);
            html = Meta(html, "name", "twitter:description", description);
            html = Meta(html, "name", "twitter:image", image);
            // The default picture's size would be wrong for a trip's photo.
            html = new Regex(@"<meta\s+property=""og:image:(width|height)""[^>]*>\s*", RegexOptions.IgnoreCase).Replace(html, "");
            // The page's own address, not the home page's.
            html = new Regex(@"<link\s+rel=""canonical""[^>]*>", RegexOptions.IgnoreCase).Replace(html, $@"<link rel=""canonical"" href=""{E(url)}"">", 1);
            if (head != null) html = html.Replace("</head>", head + "\n</head>");
            if (body != null) html = new Regex(@"<app-root>\s*</app-root>", RegexOptions.IgnoreCase).Replace(html, $"<app-root>{body}</app-root>", 1);
            return html;
        }

        private static string? TripLength(Trip trip)
        {
            if (trip.StartDate == null || trip.EndDate == null) return null;
            var days = (trip.EndDate.Value.Date - trip.StartDate.Value.Date).Days + 1;
            if (days < 1) return null;
            if (days == 1) return "1 day";
            return $"{days} days, {days - 1} night{(days - 1 == 1 ? "" : "s")}";
        }

        private static string? DateRange(Trip trip)
        {
            if (trip.StartDate == null) return null;
            var start = trip.StartDate.Value;
            var end = trip.EndDate ?? start;
            if (start.Date == end.Date) return start.ToString("d MMM yyyy");
            return start.Year == end.Year
                ? $"{start:d MMM} – {end:d MMM yyyy}"
                : $"{start:d MMM yyyy} – {end:d MMM yyyy}";
        }

        private async Task<(Trip? trip, string? role)> TripAndRole(Guid tripId)
        {
            var firebaseUid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(firebaseUid)) return (null, null);
            var userId = await _dbContext.Users.Where(u => u.FirebaseId == firebaseUid)
                .Select(u => (Guid?)u.Id).FirstOrDefaultAsync();
            if (userId == null) return (null, null);
            var role = await _dbContext.TripMembers
                .Where(m => m.TripId == tripId && m.UserId == userId)
                .Select(m => m.Role).FirstOrDefaultAsync();
            if (role == null) return (null, null);
            var trip = await _dbContext.Trips.FirstOrDefaultAsync(t => t.Id == tripId);
            return (trip, role);
        }
    }
}
