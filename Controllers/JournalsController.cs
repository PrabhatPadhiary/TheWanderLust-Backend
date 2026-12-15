using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;
using TheWanderLustWebAPI.Models.Dtos;
using TheWanderLustWebAPI.Services;
using TheWanderLustWebAPI.Settings;

namespace TheWanderLustWebAPI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class JournalsController : ControllerBase
    {
        private readonly AppDbContext _dbContext;
        private readonly CloudinaryService _cloudinaryService;
        private readonly ILogger<JournalsController> _logger;
        private readonly StoryNotifier _notifier;
        private readonly ModerationService _moderation;
        private readonly PlaceCoordinates _coordinates;
        // Coordinates looked up again per request, at most (see PlaceCoordinates).
        private const int RefreshPerRequest = 10;

        public JournalsController(AppDbContext dbContext, CloudinaryService cloudinaryService, ILogger<JournalsController> logger,
            StoryNotifier notifier, ModerationService moderation, PlaceCoordinates coordinates)
        {
            _coordinates = coordinates;
            _moderation = moderation;
            _dbContext = dbContext;
            _cloudinaryService = cloudinaryService;
            _logger = logger;
            _notifier = notifier;
        }

        /// <summary>
        /// Public published journals, newest first (the latest FeedLimit). No auth
        /// required; signed in, each says whether you liked it, and stories from
        /// people you blocked or ones you hid / reported are left out.
        /// One database round trip for the stories (plus finding who you are).
        /// </summary>
        [HttpGet("feed")]
        public async Task<IActionResult> GetFeed()
        {
            var userId = await GetCurrentUserId();
            var uid = userId ?? Guid.Empty;
            var signedIn = userId.HasValue;

            var journals = await _dbContext.Journals
                .AsNoTracking()
                .Where(j => j.Status == "published" && j.Visibility == "public" && j.User.IsActive)
                .Where(j => !signedIn || (
                    !_dbContext.UserBlocks.Any(b => b.BlockerId == uid && b.BlockedId == j.UserId)
                    && !_dbContext.HiddenJournals.Any(h => h.UserId == uid && h.JournalId == j.Id)))
                .OrderByDescending(j => j.PublishedAt)
                .Take(FeedLimit)
                .Select(j => new
                {
                    j.Id,
                    j.Title,
                    j.Body,
                    j.Destination,
                    j.Destinations,
                    j.StartDate,
                    j.EndDate,
                    j.TravelersCount,
                    j.Budget,
                    j.Currency,
                    j.ProTips,
                    j.Vibes,
                    j.LikesCount,
                    j.CommentsCount,
                    j.PublishedAt,
                    j.CreatedAt,
                    Author = new { j.User.Id, j.User.Name, j.User.PhotoUrl },
                    Places = j.Places.Select(p => new
                    {
                        p.Id,
                        p.PlaceName,
                        p.Category,
                        p.GooglePlaceId,
                        p.Latitude,
                        p.Longitude
                    }),
                    Photos = j.Photos.OrderBy(ph => ph.Order).Select(ph => new
                    {
                        ph.Id,
                        ph.Url,
                        ph.Order
                    }),
                    IsLiked = signedIn && _dbContext.JournalLikes.Any(l => l.JournalId == j.Id && l.UserId == uid)
                })
                .ToListAsync();

            return Ok(journals);
        }

        // The feed returns at most this many of the newest stories.
        private const int FeedLimit = 60;

        /// <summary>
        /// Public, published journals that tag a place (by Google place id),
        /// newest first: "Stories from Wayraa travellers" on a place's page.
        /// Same shape as the feed. No auth required (isLiked when signed in).
        /// </summary>
        [HttpGet("by-place/{googlePlaceId}")]
        public async Task<IActionResult> GetByPlace(string googlePlaceId, [FromQuery] int? limit)
        {
            if (string.IsNullOrWhiteSpace(googlePlaceId))
                return BadRequest("Place id is required.");

            var take = Math.Clamp(limit ?? 10, 1, 30);
            var userId = await GetCurrentUserId();
            HashSet<Guid> likedIds = userId.HasValue
                ? new HashSet<Guid>(await _dbContext.JournalLikes
                    .Where(l => l.UserId == userId.Value)
                    .Select(l => l.JournalId)
                    .ToListAsync())
                : new HashSet<Guid>();

            var (blocked, hidden) = await ExclusionsFor(userId);

            var journals = await _dbContext.Journals
                .Where(j => j.Status == "published" && j.Visibility == "public" && j.User.IsActive
                    && j.Places.Any(p => p.GooglePlaceId == googlePlaceId))
                .Where(j => !blocked.Contains(j.UserId) && !hidden.Contains(j.Id))
                .OrderByDescending(j => j.PublishedAt)
                .Take(take)
                .Select(j => new
                {
                    j.Id,
                    j.Title,
                    j.Body,
                    j.Destination,
                    j.Destinations,
                    j.StartDate,
                    j.EndDate,
                    j.Vibes,
                    j.LikesCount,
                    j.CommentsCount,
                    j.PublishedAt,
                    j.CreatedAt,
                    Author = new { j.User.Id, j.User.Name, j.User.PhotoUrl },
                    Photos = j.Photos.OrderBy(ph => ph.Order).Select(ph => new { ph.Id, ph.Url, ph.Order })
                })
                .ToListAsync();

            return Ok(journals.Select(j => new
            {
                j.Id,
                j.Title,
                j.Body,
                j.Destination,
                j.Destinations,
                j.StartDate,
                j.EndDate,
                j.Vibes,
                j.LikesCount,
                j.CommentsCount,
                j.PublishedAt,
                j.CreatedAt,
                j.Author,
                j.Photos,
                IsLiked = likedIds.Contains(j.Id)
            }));
        }

        /// <summary>
        /// A traveller's public profile: their name, photo and join date, plus
        /// their published, public stories (newest first, same shape as the
        /// feed). No auth required. Only what they chose to publish is shown:
        /// never email, drafts, hidden stories or trips. Signed in, stories you
        /// hid or reported are left out, and if you blocked them the stories
        /// are empty and `isBlocked` is true (so the page can offer Unblock).
        /// Suspended or unknown accounts are 404.
        /// </summary>
        [HttpGet("by-author/{userId:guid}")]
        public async Task<IActionResult> GetByAuthor(Guid userId)
        {
            // Three round trips: who's asking, the person (with counts), their stories.
            var viewerId = await GetCurrentUserId();
            var uid = viewerId ?? Guid.Empty;
            var signedIn = viewerId.HasValue;

            var author = await _dbContext.Users
                .AsNoTracking()
                .Where(u => u.Id == userId && u.IsActive)
                .Select(u => new
                {
                    u.Id,
                    u.Name,
                    u.PhotoUrl,
                    u.CoverPhotoUrl,
                    u.Bio,
                    JoinedAt = u.CreatedAt,
                    IsBlocked = signedIn && _dbContext.UserBlocks.Any(b => b.BlockerId == uid && b.BlockedId == u.Id),
                    StoryCount = _dbContext.Journals.Count(j => j.UserId == u.Id && j.Status == "published" && j.Visibility == "public"),
                    // Photos across their public stories.
                    PhotosCount = _dbContext.JournalPhotos
                        .Count(ph => ph.Journal.UserId == u.Id && ph.Journal.Status == "published" && ph.Journal.Visibility == "public")
                })
                .FirstOrDefaultAsync();
            if (author == null)
                return NotFound("Traveller not found.");

            // Their traveller rank: just the level and name, not what it's made of.
            var rank = author.IsBlocked ? null : await RankCalculator.ForUserAsync(_dbContext, userId);

            if (!author.IsBlocked)
                await _coordinates.RefreshStoriesAsync(
                    p => p.Journal.UserId == userId && p.Journal.Status == "published" && p.Journal.Visibility == "public",
                    RefreshPerRequest, HttpContext.RequestAborted);

            var authorRef = new { author.Id, author.Name, author.PhotoUrl };
            var stories = author.IsBlocked ? new List<object>() : (await _dbContext.Journals
                .AsNoTracking()
                .Where(j => j.UserId == userId && j.Status == "published" && j.Visibility == "public")
                .Where(j => !signedIn || !_dbContext.HiddenJournals.Any(h => h.UserId == uid && h.JournalId == j.Id))
                .OrderByDescending(j => j.PublishedAt)
                .Take(AuthorStoriesLimit)
                .Select(j => new
                {
                    j.Id,
                    j.Title,
                    j.Destination,
                    j.Destinations,
                    j.StartDate,
                    j.EndDate,
                    j.Vibes,
                    j.LikesCount,
                    j.CommentsCount,
                    j.PublishedAt,
                    j.CreatedAt,
                    Photos = j.Photos.OrderBy(ph => ph.Order).Select(ph => new { ph.Id, ph.Url, ph.Order }),
                    // Where it is on a map: the middle of its tagged places.
                    Lat = j.Places.Where(p => p.Latitude != null && p.Longitude != null).Average(p => p.Latitude),
                    Lng = j.Places.Where(p => p.Latitude != null && p.Longitude != null).Average(p => p.Longitude),
                    IsLiked = signedIn && _dbContext.JournalLikes.Any(l => l.JournalId == j.Id && l.UserId == uid)
                })
                .ToListAsync())
                .Select(j => (object)new
                {
                    j.Id,
                    j.Title,
                    j.Destination,
                    j.Destinations,
                    j.StartDate,
                    j.EndDate,
                    j.Vibes,
                    j.LikesCount,
                    j.CommentsCount,
                    j.PublishedAt,
                    j.CreatedAt,
                    Author = authorRef,
                    j.Photos,
                    Point = j.Lat != null && j.Lng != null ? new { Lat = j.Lat.Value, Lng = j.Lng.Value } : null,
                    j.IsLiked
                })
                .ToList();

            // You and them (signed in, someone else, not blocked): trips you're
            // both on, and places you've both been.
            int? tripsTogether = null;
            List<string>? sharedPlaces = null;
            if (signedIn && uid != userId && !author.IsBlocked)
            {
                tripsTogether = await _dbContext.Trips.CountAsync(t =>
                    (t.UserId == uid || t.Members.Any(m => m.UserId == uid)) &&
                    (t.UserId == userId || t.Members.Any(m => m.UserId == userId)));

                // Their places: where their public stories are from.
                var theirs = (await _dbContext.Journals
                    .Where(j => j.UserId == userId && j.Status == "published" && j.Visibility == "public")
                    .Select(j => new { j.Destination, j.Destinations })
                    .ToListAsync())
                    .SelectMany(j => AllDestinations(j.Destination, j.Destinations))
                    .ToList();
                // Yours: stops on your trips that have ended, and your stories.
                var today = DateTime.UtcNow.Date;
                var yourTrips = await _dbContext.TripDestinations
                    .Where(d => (d.Trip.UserId == uid || d.Trip.Members.Any(m => m.UserId == uid))
                        && d.Trip.EndDate != null && d.Trip.EndDate.Value.Date < today)
                    .Select(d => d.Name)
                    .ToListAsync();
                var yourStories = (await _dbContext.Journals
                    .Where(j => j.UserId == uid && j.Status == "published")
                    .Select(j => new { j.Destination, j.Destinations })
                    .ToListAsync())
                    .SelectMany(j => AllDestinations(j.Destination, j.Destinations))
                    .ToList();
                var yours = new HashSet<string>(yourTrips.Concat(yourStories).Select(CityKey).Where(k => k.Length > 0));
                sharedPlaces = theirs
                    .Select(d => (Key: CityKey(d), Label: (d ?? "").Split(',')[0].Trim()))
                    .Where(p => p.Key.Length > 0 && yours.Contains(p.Key))
                    .GroupBy(p => p.Key)
                    .Select(g => g.First().Label)
                    .ToList();
            }

            return Ok(new
            {
                Author = new { author.Id, author.Name, author.PhotoUrl, author.CoverPhotoUrl, author.Bio, author.JoinedAt },
                author.IsBlocked,
                author.StoryCount,
                author.PhotosCount,
                TripsTogether = tripsTogether,
                SharedPlaces = sharedPlaces,
                Rank = rank == null ? null : new { rank.Level, rank.Name },
                Stories = stories
            });
        }

        /// <summary>A story's destinations: the list when it has several, else just the one.</summary>
        private static IEnumerable<string> AllDestinations(string? destination, List<string>? destinations) =>
            destinations != null && destinations.Count > 0
                ? destinations
                : (string.IsNullOrWhiteSpace(destination) ? Enumerable.Empty<string>() : new[] { destination });

        /// <summary>
        /// Clean up a story's destinations: trimmed, blanks and repeats
        /// dropped, <paramref name="main"/> first, at most MaxDestinations.
        /// Null when there's only one (the story then just uses Destination).
        /// </summary>
        private static List<string>? NormalizeDestinations(string main, IEnumerable<string>? list)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var d in new[] { main }.Concat(list ?? Enumerable.Empty<string>()))
            {
                var name = d?.Trim();
                if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;
                result.Add(name);
                if (result.Count == MaxDestinations) break;
            }
            return result.Count > 1 ? result : null;
        }

        /// <summary>"Kyoto, Japan" -> "kyoto": the city part, for matching places by name.</summary>
        private static string CityKey(string? place) =>
            (place ?? "").Split(',')[0].Trim().ToLowerInvariant();

        // A profile lists at most this many of the newest stories.
        private const int AuthorStoriesLimit = 50;

        /// <summary>
        /// Get my journals (drafts + published). Auth required.
        /// </summary>
        [HttpGet("mine")]
        [Authorize]
        public async Task<IActionResult> GetMine()
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            await _coordinates.RefreshStoriesAsync(p => p.Journal.UserId == userId.Value, RefreshPerRequest, HttpContext.RequestAborted);

            var journals = await _dbContext.Journals
                .Include(j => j.Places)
                .Include(j => j.Photos)
                .Include(j => j.User)
                .Where(j => j.UserId == userId.Value)
                .OrderByDescending(j => j.UpdatedAt)
                .Select(j => new
                {
                    j.Id,
                    // Same shape as the feed, so the app can show the same cards.
                    Author = new { j.User.Id, j.User.Name, j.User.PhotoUrl },
                    Photos = j.Photos.OrderBy(ph => ph.Order).Select(ph => new { ph.Id, ph.Url, ph.Order }),
                    j.TripId,
                    j.Title,
                    j.Body,
                    j.Destination,
                    j.Destinations,
                    j.StartDate,
                    j.EndDate,
                    j.TravelersCount,
                    j.Budget,
                    j.Currency,
                    j.Visibility,
                    j.ProTips,
                    j.Vibes,
                    j.Status,
                    j.LikesCount,
                    j.CommentsCount,
                    // You can like your own stories too.
                    IsLiked = _dbContext.JournalLikes.Any(l => l.JournalId == j.Id && l.UserId == userId.Value),
                    j.CreatedAt,
                    j.UpdatedAt,
                    j.PublishedAt,
                    Places = j.Places.Select(p => new
                    {
                        p.Id,
                        p.PlaceName,
                        p.Category,
                        p.GooglePlaceId,
                        p.Latitude,
                        p.Longitude
                    })
                })
                .ToListAsync();

            return Ok(journals);
        }

        /// <summary>
        /// Stories you liked, most recently liked first (the latest LikedLimit),
        /// in the feed's shape. Only ones still public and published; stories by
        /// people you blocked, or that you hid / reported, are left out.
        /// Auth required.
        /// </summary>
        [HttpGet("liked")]
        [Authorize]
        public async Task<IActionResult> GetLiked()
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();
            var uid = userId.Value;

            var journals = await _dbContext.JournalLikes
                .AsNoTracking()
                .Where(l => l.UserId == uid)
                .Where(l => l.Journal.Status == "published" && l.Journal.Visibility == "public" && l.Journal.User.IsActive)
                .Where(l => !_dbContext.UserBlocks.Any(b => b.BlockerId == uid && b.BlockedId == l.Journal.UserId)
                    && !_dbContext.HiddenJournals.Any(h => h.UserId == uid && h.JournalId == l.JournalId))
                .OrderByDescending(l => l.CreatedAt)
                .Take(LikedLimit)
                .Select(l => new
                {
                    l.Journal.Id,
                    l.Journal.Title,
                    l.Journal.Body,
                    l.Journal.Destination,
                    l.Journal.Destinations,
                    l.Journal.StartDate,
                    l.Journal.EndDate,
                    l.Journal.TravelersCount,
                    l.Journal.Budget,
                    l.Journal.Currency,
                    l.Journal.ProTips,
                    l.Journal.Vibes,
                    l.Journal.LikesCount,
                    l.Journal.CommentsCount,
                    l.Journal.PublishedAt,
                    l.Journal.CreatedAt,
                    LikedAt = l.CreatedAt,
                    Author = new { l.Journal.User.Id, l.Journal.User.Name, l.Journal.User.PhotoUrl },
                    Places = l.Journal.Places.Select(p => new
                    {
                        p.Id,
                        p.PlaceName,
                        p.Category,
                        p.GooglePlaceId,
                        p.Latitude,
                        p.Longitude
                    }),
                    Photos = l.Journal.Photos.OrderBy(ph => ph.Order).Select(ph => new { ph.Id, ph.Url, ph.Order }),
                    IsLiked = true
                })
                .ToListAsync();

            return Ok(journals);
        }

        // "Liked stories" lists at most this many of the latest.
        private const int LikedLimit = 100;

        /// <summary>
        /// Get a single journal by id. Public published journals are accessible to all.
        /// Private or draft journals are only accessible to the author.
        /// </summary>
        [HttpGet("{id}")]
        public async Task<IActionResult> GetById(Guid id)
        {
            var journal = await _dbContext.Journals
                .Include(j => j.User)
                .Include(j => j.Places)
                .Include(j => j.Photos)
                .FirstOrDefaultAsync(j => j.Id == id);

            if (journal == null)
                return NotFound("Journal not found.");

            // If it's not public+published (or its author is suspended), only the author can view
            if (journal.Status != "published" || journal.Visibility != "public" || !journal.User.IsActive)
            {
                var requesterId = await GetCurrentUserId();
                if (requesterId == null || journal.UserId != requesterId.Value)
                    return NotFound("Journal not found.");
            }

            // Check if current user has liked this journal
            var userId = await GetCurrentUserId();
            var isLikedByMe = userId.HasValue && await _dbContext.JournalLikes
                .AnyAsync(l => l.JournalId == id && l.UserId == userId.Value);

            // Someone you blocked: their story isn't shown (as if it's gone);
            // nor are their comments on anyone's story.
            var (blockedUsers, _) = await ExclusionsFor(userId);
            if (blockedUsers.Contains(journal.UserId))
                return NotFound("Journal not found.");

            await _coordinates.RefreshAsync(journal.Places, RefreshPerRequest, HttpContext.RequestAborted);

            // Fetch comments with author info
            var comments = await _dbContext.JournalComments
                .Include(c => c.User)
                .Where(c => c.JournalId == id && !blockedUsers.Contains(c.UserId) && c.User.IsActive)
                .OrderBy(c => c.CreatedAt)
                .Select(c => new
                {
                    c.Id,
                    c.ParentCommentId,
                    c.Body,
                    c.CreatedAt,
                    c.UpdatedAt,
                    Author = new { c.User.Id, c.User.Name, c.User.PhotoUrl }
                })
                .ToListAsync();

            // "Liked by Avipsa, Rahul and 6 others": the latest few who liked it
            // (not you: the app says "You" itself; not people you blocked).
            var likedBy = await _dbContext.JournalLikes
                .AsNoTracking()
                .Where(l => l.JournalId == id && l.User.IsActive
                    && (!userId.HasValue || l.UserId != userId.Value)
                    && !blockedUsers.Contains(l.UserId))
                .OrderByDescending(l => l.CreatedAt)
                .Take(LikedByPreview)
                .Select(l => new { l.User.Id, l.User.Name, l.User.PhotoUrl })
                .ToListAsync();

            return Ok(new
            {
                journal.Id,
                journal.UserId,
                journal.TripId,
                journal.Title,
                journal.Body,
                journal.Destination,
                journal.Destinations,
                journal.StartDate,
                journal.EndDate,
                journal.TravelersCount,
                journal.Budget,
                journal.Currency,
                journal.Visibility,
                journal.ProTips,
                Vibes = journal.Vibes != null
                    ? journal.Vibes.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    : Array.Empty<string>(),
                journal.Status,
                journal.LikesCount,
                journal.CommentsCount,
                journal.CreatedAt,
                journal.UpdatedAt,
                journal.PublishedAt,
                IsLikedByMe = isLikedByMe,
                LikedBy = likedBy,
                Author = new { journal.User.Id, journal.User.Name, journal.User.PhotoUrl },
                Photos = journal.Photos
                    .OrderBy(p => p.Order)
                    .Select(p => new { p.Id, p.Url, p.Caption, p.Order }),
                Places = journal.Places.Select(p => new
                {
                    p.Id,
                    p.PlaceName,
                    p.Category,
                    p.GooglePlaceId,
                    p.Latitude,
                    p.Longitude
                }),
                Comments = comments
            });
        }

        /// <summary>
        /// Create a new journal. Auth required.
        /// </summary>
        [EnableRateLimiting(RateLimits.Uploads)]
        [HttpPost]
        [Authorize]
        public async Task<IActionResult> Create([FromBody] CreateJournalDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto?.Title))
                return BadRequest("Title is required.");

            if (string.IsNullOrWhiteSpace(dto.Body))
                return BadRequest("Body is required.");

            // The main destination: as sent, else the first of the list.
            if (string.IsNullOrWhiteSpace(dto.Destination))
                dto.Destination = dto.Destinations?.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))?.Trim();
            if (string.IsNullOrWhiteSpace(dto.Destination))
                return BadRequest("Destination is required.");

            var tooLong = TooLong(dto.Title, dto.Body, dto.Destination, dto.ProTips, dto.Places?.Count ?? 0, dto.Destinations);
            if (tooLong != null)
                return BadRequest(tooLong);

            var validVisibility = new[] { "public", "private" };
            var visibility = string.IsNullOrWhiteSpace(dto.Visibility) ? "private" : dto.Visibility.ToLower();
            if (!validVisibility.Contains(visibility))
                return BadRequest("Visibility must be 'public' or 'private'.");

            var validStatus = new[] { "draft", "published" };
            var status = string.IsNullOrWhiteSpace(dto.Status) ? "draft" : dto.Status.ToLower();
            if (!validStatus.Contains(status))
                return BadRequest("Status must be 'draft' or 'published'.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var journal = new Journal
            {
                Id = Guid.NewGuid(),
                UserId = userId.Value,
                TripId = dto.TripId,
                Title = dto.Title,
                Body = dto.Body,
                Destination = dto.Destination.Trim(),
                Destinations = NormalizeDestinations(dto.Destination, dto.Destinations),
                StartDate = dto.StartDate.HasValue ? DateTime.SpecifyKind(dto.StartDate.Value, DateTimeKind.Utc) : null,
                EndDate = dto.EndDate.HasValue ? DateTime.SpecifyKind(dto.EndDate.Value, DateTimeKind.Utc) : null,
                TravelersCount = dto.TravelersCount,
                Budget = dto.Budget,
                Currency = dto.Currency,
                Visibility = visibility,
                ProTips = dto.ProTips,
                Vibes = dto.Vibes != null && dto.Vibes.Count > 0
                    ? string.Join(",", dto.Vibes.Select(v => v.Trim().ToLower()))
                    : null,
                Status = status,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PublishedAt = status == "published" ? DateTime.UtcNow : null
            };

            _dbContext.Journals.Add(journal);

            // Add places if provided
            if (dto.Places != null && dto.Places.Count > 0)
            {
                foreach (var p in dto.Places)
                {
                    if (string.IsNullOrWhiteSpace(p.PlaceName))
                        continue;

                    _dbContext.JournalPlaces.Add(new JournalPlace
                    {
                        Id = Guid.NewGuid(),
                        JournalId = journal.Id,
                        PlaceName = p.PlaceName,
                        Category = string.IsNullOrWhiteSpace(p.Category) ? "other" : p.Category.ToLower(),
                        GooglePlaceId = p.GooglePlaceId,
                        Latitude = p.Latitude,
                        Longitude = p.Longitude
                    });
                }
            }

            await _dbContext.SaveChangesAsync();
            await TellTripAboutStory(journal);

            return Ok(new
            {
                journal.Id,
                journal.Title,
                journal.Status,
                journal.Visibility,
                journal.CreatedAt
            });
        }

        /// <summary>Up in Community for the first time: the others on its trip hear about it.</summary>
        private async Task TellTripAboutStory(Journal journal)
        {
            if (journal.TripId == null || journal.Status != "published" || journal.Visibility != "public") return;
            var authorName = await _dbContext.Users.Where(u => u.Id == journal.UserId).Select(u => u.Name).FirstOrDefaultAsync();
            await _notifier.PublishedAsync(journal, authorName);
        }

        /// <summary>
        /// Update a journal. Only the author can update.
        /// </summary>
        [EnableRateLimiting(RateLimits.Uploads)]
        [HttpPut("{id}")]
        [Authorize]
        public async Task<IActionResult> Update(Guid id, [FromBody] UpdateJournalDto dto)
        {
            var tooLong = dto == null ? null : TooLong(dto.Title, dto.Body, dto.Destination, dto.ProTips, dto.Places?.Count ?? 0, dto.Destinations);
            if (tooLong != null)
                return BadRequest(tooLong);

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var journal = await _dbContext.Journals
                .Include(j => j.Places)
                .FirstOrDefaultAsync(j => j.Id == id && j.UserId == userId.Value);

            if (journal == null)
                return NotFound("Journal not found.");

            if (!string.IsNullOrWhiteSpace(dto.Title))
                journal.Title = dto.Title;

            if (dto.Body != null)
                journal.Body = dto.Body;

            if (dto.Destinations != null)
            {
                // New list: its first is the main one unless Destination is also sent.
                var main = !string.IsNullOrWhiteSpace(dto.Destination)
                    ? dto.Destination.Trim()
                    : dto.Destinations.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))?.Trim();
                if (!string.IsNullOrWhiteSpace(main))
                {
                    journal.Destination = main;
                    journal.Destinations = NormalizeDestinations(main, dto.Destinations);
                }
            }
            else if (!string.IsNullOrWhiteSpace(dto.Destination))
            {
                // Only the main one changed (e.g. the website, which doesn't
                // know the list yet): swap it in at the front of the list.
                var old = journal.Destination;
                journal.Destination = dto.Destination.Trim();
                if (journal.Destinations != null)
                    journal.Destinations = NormalizeDestinations(
                        journal.Destination,
                        journal.Destinations.Where(d => !string.Equals(d, old, StringComparison.OrdinalIgnoreCase)));
            }

            if (dto.TripId.HasValue)
                journal.TripId = dto.TripId.Value == Guid.Empty ? null : dto.TripId;

            if (dto.StartDate.HasValue)
                journal.StartDate = DateTime.SpecifyKind(dto.StartDate.Value, DateTimeKind.Utc);

            if (dto.EndDate.HasValue)
                journal.EndDate = DateTime.SpecifyKind(dto.EndDate.Value, DateTimeKind.Utc);

            if (dto.TravelersCount.HasValue)
                journal.TravelersCount = dto.TravelersCount;

            if (dto.Budget.HasValue)
                journal.Budget = dto.Budget;

            if (dto.Currency != null)
                journal.Currency = dto.Currency;

            if (!string.IsNullOrWhiteSpace(dto.Visibility))
            {
                var vis = dto.Visibility.ToLower();
                if (vis != "public" && vis != "private")
                    return BadRequest("Visibility must be 'public' or 'private'.");
                journal.Visibility = vis;
            }

            if (dto.ProTips != null)
                journal.ProTips = dto.ProTips;

            if (dto.Vibes != null)
                journal.Vibes = dto.Vibes.Count > 0
                    ? string.Join(",", dto.Vibes.Select(v => v.Trim().ToLower()))
                    : null;

            if (!string.IsNullOrWhiteSpace(dto.Status))
            {
                var newStatus = dto.Status.ToLower();
                if (newStatus != "draft" && newStatus != "published")
                    return BadRequest("Status must be 'draft' or 'published'.");

                // Set PublishedAt when first published
                if (newStatus == "published" && journal.Status != "published")
                    journal.PublishedAt = DateTime.UtcNow;

                journal.Status = newStatus;
            }

            // Replace places if provided
            if (dto.Places != null)
            {
                // Coordinates sent back unchanged keep their date (30 days at most).
                var dates = journal.Places
                    .Where(p => p.Latitude != null && !string.IsNullOrEmpty(p.GooglePlaceId))
                    .GroupBy(p => (p.GooglePlaceId, p.Latitude, p.Longitude))
                    .ToDictionary(g => g.Key, g => g.First().CoordinatesAt);
                _dbContext.JournalPlaces.RemoveRange(journal.Places);

                foreach (var p in dto.Places)
                {
                    if (string.IsNullOrWhiteSpace(p.PlaceName))
                        continue;

                    _dbContext.JournalPlaces.Add(new JournalPlace
                    {
                        Id = Guid.NewGuid(),
                        JournalId = journal.Id,
                        PlaceName = p.PlaceName,
                        Category = string.IsNullOrWhiteSpace(p.Category) ? "other" : p.Category.ToLower(),
                        GooglePlaceId = p.GooglePlaceId,
                        Latitude = p.Latitude,
                        Longitude = p.Longitude,
                        CoordinatesAt = dates.GetValueOrDefault((p.GooglePlaceId, p.Latitude, p.Longitude))
                    });
                }
            }

            journal.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();
            await TellTripAboutStory(journal);

            // Reload places for response
            var updatedPlaces = await _dbContext.JournalPlaces
                .Where(p => p.JournalId == journal.Id)
                .Select(p => new { p.Id, p.PlaceName, p.Category, p.GooglePlaceId, p.Latitude, p.Longitude })
                .ToListAsync();

            return Ok(new
            {
                journal.Id,
                journal.TripId,
                journal.Title,
                journal.Body,
                journal.Destination,
                journal.Destinations,
                journal.StartDate,
                journal.EndDate,
                journal.TravelersCount,
                journal.Budget,
                journal.Currency,
                journal.Visibility,
                journal.ProTips,
                journal.Vibes,
                journal.Status,
                journal.LikesCount,
                journal.CommentsCount,
                journal.CreatedAt,
                journal.UpdatedAt,
                journal.PublishedAt,
                Places = updatedPlaces
            });
        }

        /// <summary>
        /// Delete a journal. Only the author can delete.
        /// </summary>
        [HttpDelete("{id}")]
        [Authorize]
        public async Task<IActionResult> Delete(Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var journal = await _dbContext.Journals
                .FirstOrDefaultAsync(j => j.Id == id && j.UserId == userId.Value);

            if (journal == null)
                return NotFound("Journal not found.");

            _dbContext.Journals.Remove(journal);
            await _dbContext.SaveChangesAsync();

            // Its photos too (uploaded under journals/{id}/). The story is gone
            // either way; a failure here only leaves files behind, so log it.
            try
            {
                await _cloudinaryService.DeleteFolderAsync($"journals/{id}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete Cloudinary photos for journal {JournalId}.", id);
            }

            return Ok(new { message = "Journal deleted." });
        }

        /// <summary>
        /// Upload photos for a journal. Only the author can upload. Max 10 files, 5MB each.
        /// Photos are stored in Cloudinary under journals/{journalId}/.
        /// </summary>
        [EnableRateLimiting(RateLimits.Uploads)]
        [HttpPost("{id}/photos")]
        [Authorize]
        public async Task<IActionResult> UploadPhotos(Guid id, [FromForm] List<IFormFile> files)
        {
            if (files == null || files.Count == 0)
                return BadRequest("At least one file is required.");

            if (files.Count > 10)
                return BadRequest("Maximum 10 files allowed per upload.");

            const long maxFileSize = 5 * 1024 * 1024; // 5MB
            foreach (var file in files)
            {
                if (file.Length > maxFileSize)
                    return BadRequest($"File '{file.FileName}' exceeds the 5MB limit.");

                if (!file.ContentType.StartsWith("image/"))
                    return BadRequest($"File '{file.FileName}' is not an image.");
            }

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var journal = await _dbContext.Journals
                .FirstOrDefaultAsync(j => j.Id == id && j.UserId == userId.Value);

            if (journal == null)
                return NotFound("Journal not found.");

            var existing = await _dbContext.JournalPhotos.CountAsync(p => p.JournalId == id);
            if (existing + files.Count > MaxPhotosPerStory)
                return BadRequest($"A story can have up to {MaxPhotosPerStory} photos.");

            var currentMaxOrder = await _dbContext.JournalPhotos
                .Where(p => p.JournalId == id)
                .MaxAsync(p => (int?)p.Order) ?? 0;

            var uploadedPhotos = new List<object>();

            foreach (var file in files)
            {
                var url = await _cloudinaryService.UploadImageAsync(file, $"journals/{id}");

                currentMaxOrder++;

                var photo = new JournalPhoto
                {
                    Id = Guid.NewGuid(),
                    JournalId = id,
                    Url = url,
                    Order = currentMaxOrder,
                    CreatedAt = DateTime.UtcNow
                };

                _dbContext.JournalPhotos.Add(photo);
                uploadedPhotos.Add(new
                {
                    photo.Id,
                    photo.Url,
                    photo.Caption,
                    photo.Order,
                    photo.CreatedAt
                });
            }

            await _dbContext.SaveChangesAsync();

            return Ok(uploadedPhotos);
        }

        /// <summary>
        /// Get all photos for a journal.
        /// </summary>
        [HttpGet("{id}/photos")]
        public async Task<IActionResult> GetPhotos(Guid id)
        {
            var journal = await _dbContext.Journals.FirstOrDefaultAsync(j => j.Id == id);
            if (journal == null)
                return NotFound("Journal not found.");

            // If not public+published, only the author can view photos
            if (journal.Status != "published" || journal.Visibility != "public")
            {
                var userId = await GetCurrentUserId();
                if (userId == null || journal.UserId != userId.Value)
                    return NotFound("Journal not found.");
            }

            var photos = await _dbContext.JournalPhotos
                .Where(p => p.JournalId == id)
                .OrderBy(p => p.Order)
                .Select(p => new
                {
                    p.Id,
                    p.Url,
                    p.Caption,
                    p.Order,
                    p.CreatedAt
                })
                .ToListAsync();

            return Ok(photos);
        }

        /// <summary>
        /// Delete a photo from a journal. Only the author can delete.
        /// </summary>
        [HttpDelete("{journalId}/photos/{photoId}")]
        [Authorize]
        public async Task<IActionResult> DeletePhoto(Guid journalId, Guid photoId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var journal = await _dbContext.Journals
                .FirstOrDefaultAsync(j => j.Id == journalId && j.UserId == userId.Value);

            if (journal == null)
                return NotFound("Journal not found.");

            var photo = await _dbContext.JournalPhotos
                .FirstOrDefaultAsync(p => p.Id == photoId && p.JournalId == journalId);

            if (photo == null)
                return NotFound("Photo not found.");

            _dbContext.JournalPhotos.Remove(photo);
            await _dbContext.SaveChangesAsync();

            try
            {
                await _cloudinaryService.DeleteImageByUrlAsync(photo.Url);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete Cloudinary photo {PhotoId} of journal {JournalId}.", photoId, journalId);
            }

            return Ok(new { message = "Photo deleted." });
        }

        /// <summary>
        /// Set the order of a journal's photos (the first is the cover). Only the
        /// author can reorder. Body: the photo ids in the new order; photos not
        /// listed keep their place after them.
        /// </summary>
        [HttpPut("{id}/photos/order")]
        [Authorize]
        public async Task<IActionResult> ReorderPhotos(Guid id, [FromBody] List<Guid> photoIds)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var journal = await _dbContext.Journals
                .Include(j => j.Photos)
                .FirstOrDefaultAsync(j => j.Id == id && j.UserId == userId.Value);
            if (journal == null)
                return NotFound("Journal not found.");

            var order = (photoIds ?? new List<Guid>()).Distinct().ToList();
            var position = 0;
            foreach (var photoId in order)
            {
                var photo = journal.Photos.FirstOrDefault(p => p.Id == photoId);
                if (photo != null) photo.Order = position++;
            }
            foreach (var photo in journal.Photos.Where(p => !order.Contains(p.Id)).OrderBy(p => p.Order))
                photo.Order = position++;

            journal.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();
            return Ok(journal.Photos.OrderBy(p => p.Order).Select(p => new { p.Id, p.Url, p.Order }));
        }

        // ─── Limits (well above what the app and website allow) ─────────────────

        internal const int MaxTitle = 200;
        internal const int MaxBody = 20000;
        internal const int MaxDestination = 200;
        internal const int MaxDestinations = 5;
        internal const int MaxProTips = 5000;
        internal const int MaxPlaces = 50;
        internal const int MaxPhotosPerStory = 20;
        internal const int MaxComment = 2000;

        /// <summary>Null when fine, else what's too long.</summary>
        private static string? TooLong(string? title, string? body, string? destination, string? proTips, int places, List<string>? destinations = null)
        {
            if (title?.Length > MaxTitle) return $"Title can be up to {MaxTitle} characters.";
            if (body?.Length > MaxBody) return $"A story can be up to {MaxBody} characters.";
            if (destination?.Length > MaxDestination) return $"Destination can be up to {MaxDestination} characters.";
            if (destinations != null && destinations.Any(d => d?.Length > MaxDestination))
                return $"Destination can be up to {MaxDestination} characters.";
            if (proTips?.Length > MaxProTips) return $"Tips can be up to {MaxProTips} characters.";
            if (places > MaxPlaces) return $"A story can tag up to {MaxPlaces} places.";
            return null;
        }

        // ─── Community safety: report, "not interested" ─────────────────────────

        private static readonly HashSet<string> ReportReasons = new(StringComparer.OrdinalIgnoreCase)
        {
            "spam", "inappropriate", "harassment", "false_info", "other",
        };

        public class ReportJournalDto
        {
            public string Reason { get; set; } = "other";
            public string? Details { get; set; }
        }

        /// <summary>
        /// Report a story. One report per person per story (reporting again
        /// updates it). The story is also hidden from the reporter's feed.
        /// </summary>
        [EnableRateLimiting(RateLimits.Safety)]
        [HttpPost("{id}/report")]
        [Authorize]
        public async Task<IActionResult> Report(Guid id, [FromBody] ReportJournalDto dto)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();
            var reason = (dto?.Reason ?? "").Trim().ToLowerInvariant();
            if (!ReportReasons.Contains(reason))
                return BadRequest("Pick a reason: spam, inappropriate, harassment, false_info or other.");

            var journal = await _dbContext.Journals.FirstOrDefaultAsync(j => j.Id == id);
            if (journal == null)
                return NotFound("Journal not found.");
            if (journal.UserId == userId.Value)
                return BadRequest("You can't report your own story.");

            var details = string.IsNullOrWhiteSpace(dto?.Details) ? null : dto.Details.Trim();
            if (details?.Length > 500) details = details[..500];

            var report = await _dbContext.JournalReports
                .FirstOrDefaultAsync(r => r.JournalId == id && r.ReporterId == userId.Value);
            if (report == null)
            {
                _dbContext.JournalReports.Add(new JournalReport
                {
                    Id = Guid.NewGuid(),
                    JournalId = id,
                    ReporterId = userId.Value,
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
            await HideFor(userId.Value, id);
            await _dbContext.SaveChangesAsync();

            var open = await _dbContext.JournalReports.CountAsync(r => r.JournalId == id && r.Status == "open");
            _logger.LogWarning("Story {JournalId} reported ({Reason}); {Open} open report(s) on it.", id, reason, open);
            await _moderation.ReportedAsync("story", reason, userId.Value, journal.Title);

            return Ok(new { message = "Thanks, we'll take a look." });
        }

        /// <summary>"Not interested": hide a story from your own feed.</summary>
        [EnableRateLimiting(RateLimits.Safety)]
        [HttpPost("{id}/hide")]
        [Authorize]
        public async Task<IActionResult> Hide(Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();
            if (!await _dbContext.Journals.AnyAsync(j => j.Id == id))
                return NotFound("Journal not found.");
            await HideFor(userId.Value, id);
            await _dbContext.SaveChangesAsync();
            return Ok(new { hidden = true });
        }

        /// <summary>Undo "Not interested".</summary>
        [EnableRateLimiting(RateLimits.Safety)]
        [HttpDelete("{id}/hide")]
        [Authorize]
        public async Task<IActionResult> Unhide(Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();
            _dbContext.HiddenJournals.RemoveRange(
                _dbContext.HiddenJournals.Where(h => h.UserId == userId.Value && h.JournalId == id));
            await _dbContext.SaveChangesAsync();
            return Ok(new { hidden = false });
        }

        private async Task HideFor(Guid userId, Guid journalId)
        {
            if (!await _dbContext.HiddenJournals.AnyAsync(h => h.UserId == userId && h.JournalId == journalId))
                _dbContext.HiddenJournals.Add(new HiddenJournal { Id = Guid.NewGuid(), UserId = userId, JournalId = journalId });
        }

        /// <summary>People this user blocked, and stories they hid or reported (empty when signed out).</summary>
        private async Task<(List<Guid> Blocked, List<Guid> Hidden)> ExclusionsFor(Guid? userId)
        {
            if (userId == null)
                return (new List<Guid>(), new List<Guid>());
            var blocked = await _dbContext.UserBlocks
                .Where(b => b.BlockerId == userId.Value)
                .Select(b => b.BlockedId)
                .ToListAsync();
            var hidden = await _dbContext.HiddenJournals
                .Where(h => h.UserId == userId.Value)
                .Select(h => h.JournalId)
                .ToListAsync();
            return (blocked, hidden);
        }

        private async Task<Guid?> GetCurrentUserId()
        {
            var firebaseUid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(firebaseUid))
                return null;

            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.FirebaseId == firebaseUid);
            return user?.Id;
        }

        // ─── Comments ────────────────────────────────────────────────────────────

        /// <summary>
        /// Get all comments for a journal. Public journals are accessible to all.
        /// </summary>
        [HttpGet("{id}/comments")]
        public async Task<IActionResult> GetComments(Guid id)
        {
            var journal = await _dbContext.Journals.FirstOrDefaultAsync(j => j.Id == id);
            if (journal == null)
                return NotFound("Journal not found.");

            if (journal.Status != "published" || journal.Visibility != "public")
            {
                var requesterId = await GetCurrentUserId();
                if (requesterId == null || journal.UserId != requesterId.Value)
                    return NotFound("Journal not found.");
            }

            var viewerId = await GetCurrentUserId();
            var (blockedUsers, _) = await ExclusionsFor(viewerId);
            // Comments you reported are hidden from you (their replies too).
            var reported = viewerId == null ? new List<Guid>() : await _dbContext.CommentReports
                .Where(r => r.ReporterId == viewerId.Value && r.Comment.JournalId == id)
                .Select(r => r.CommentId)
                .ToListAsync();
            var comments = await _dbContext.JournalComments
                .Include(c => c.User)
                .Where(c => c.JournalId == id && !blockedUsers.Contains(c.UserId) && c.User.IsActive
                    && !reported.Contains(c.Id)
                    && (c.ParentCommentId == null || !reported.Contains(c.ParentCommentId.Value)))
                .OrderBy(c => c.CreatedAt)
                .Select(c => new
                {
                    c.Id,
                    c.ParentCommentId,
                    c.Body,
                    c.CreatedAt,
                    c.UpdatedAt,
                    Author = new { c.User.Id, c.User.Name, c.User.PhotoUrl }
                })
                .ToListAsync();

            return Ok(comments);
        }

        /// <summary>
        /// Add a comment to a journal. Auth required.
        /// </summary>
        [EnableRateLimiting(RateLimits.Comments)]
        [HttpPost("{id}/comments")]
        [Authorize]
        public async Task<IActionResult> AddComment(Guid id, [FromBody] AddCommentDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto?.Body))
                return BadRequest("Comment body is required.");
            if (dto.Body.Trim().Length > MaxComment)
                return BadRequest($"A comment can be up to {MaxComment} characters.");

            var journal = await _dbContext.Journals.FirstOrDefaultAsync(j => j.Id == id);
            if (journal == null || journal.Status != "published" || journal.Visibility != "public")
                return NotFound("Journal not found.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            // A reply: always under a top-level comment (replies are one level deep).
            JournalComment? parent = null;
            if (dto.ParentCommentId != null)
            {
                parent = await _dbContext.JournalComments
                    .FirstOrDefaultAsync(c => c.Id == dto.ParentCommentId.Value && c.JournalId == id);
                if (parent == null)
                    return NotFound("That comment was deleted.");
            }
            var topLevelId = parent?.ParentCommentId ?? parent?.Id;

            var comment = new JournalComment
            {
                Id = Guid.NewGuid(),
                JournalId = id,
                UserId = userId.Value,
                ParentCommentId = topLevelId,
                Body = dto.Body.Trim(),
                CreatedAt = DateTime.UtcNow
            };

            _dbContext.JournalComments.Add(comment);
            journal.CommentsCount++;
            await _dbContext.SaveChangesAsync();

            var user = await _dbContext.Users.FindAsync(userId.Value);
            // Whoever wrote the comment being answered (a reply's own author when replying to a reply).
            await _notifier.CommentAddedAsync(journal, comment, user?.Name, parent?.UserId);

            return Ok(new
            {
                comment.Id,
                comment.ParentCommentId,
                comment.Body,
                comment.CreatedAt,
                comment.UpdatedAt,
                Author = new { user.Id, user.Name, user.PhotoUrl }
            });
        }

        /// <summary>
        /// Edit your own comment. Auth required.
        /// </summary>
        [EnableRateLimiting(RateLimits.Comments)]
        [HttpPut("{id}/comments/{commentId}")]
        [Authorize]
        public async Task<IActionResult> UpdateComment(Guid id, Guid commentId, [FromBody] AddCommentDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto?.Body))
                return BadRequest("Comment body is required.");
            if (dto.Body.Trim().Length > MaxComment)
                return BadRequest($"A comment can be up to {MaxComment} characters.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var comment = await _dbContext.JournalComments
                .FirstOrDefaultAsync(c => c.Id == commentId && c.JournalId == id && c.UserId == userId.Value);

            if (comment == null)
                return NotFound("Comment not found.");

            comment.Body = dto.Body.Trim();
            comment.UpdatedAt = DateTime.UtcNow;

            await _dbContext.SaveChangesAsync();

            return Ok(new
            {
                comment.Id,
                comment.Body,
                comment.CreatedAt,
                comment.UpdatedAt
            });
        }

        /// <summary>
        /// Delete your own comment (its replies go with it). Auth required.
        /// Returns how many comments went, replies included.
        /// </summary>
        [HttpDelete("{id}/comments/{commentId}")]
        [Authorize]
        public async Task<IActionResult> DeleteComment(Guid id, Guid commentId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var comment = await _dbContext.JournalComments
                .FirstOrDefaultAsync(c => c.Id == commentId && c.JournalId == id && c.UserId == userId.Value);

            if (comment == null)
                return NotFound("Comment not found.");

            // Its replies go too (the database cascades them).
            var removed = 1 + await _dbContext.JournalComments.CountAsync(c => c.ParentCommentId == commentId);
            var journal = await _dbContext.Journals.FindAsync(id);
            if (journal != null)
                journal.CommentsCount = Math.Max(0, journal.CommentsCount - removed);

            _dbContext.JournalComments.Remove(comment);
            await _dbContext.SaveChangesAsync();

            return Ok(new { message = "Comment deleted.", removed, commentsCount = journal?.CommentsCount ?? 0 });
        }

        /// <summary>
        /// Report a comment or reply. One report per person per comment
        /// (reporting again updates it). The comment is hidden from the reporter.
        /// </summary>
        [EnableRateLimiting(RateLimits.Safety)]
        [HttpPost("{id}/comments/{commentId}/report")]
        [Authorize]
        public async Task<IActionResult> ReportComment(Guid id, Guid commentId, [FromBody] ReportJournalDto dto)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();
            var reason = (dto?.Reason ?? "").Trim().ToLowerInvariant();
            if (!ReportReasons.Contains(reason))
                return BadRequest("Pick a reason: spam, inappropriate, harassment, false_info or other.");

            var comment = await _dbContext.JournalComments
                .FirstOrDefaultAsync(c => c.Id == commentId && c.JournalId == id);
            if (comment == null)
                return NotFound("That comment was deleted.");
            if (comment.UserId == userId.Value)
                return BadRequest("You can't report your own comment.");

            var details = string.IsNullOrWhiteSpace(dto?.Details) ? null : dto.Details.Trim();
            if (details?.Length > 500) details = details[..500];

            var report = await _dbContext.CommentReports
                .FirstOrDefaultAsync(r => r.CommentId == commentId && r.ReporterId == userId.Value);
            if (report == null)
            {
                _dbContext.CommentReports.Add(new CommentReport
                {
                    Id = Guid.NewGuid(),
                    CommentId = commentId,
                    ReporterId = userId.Value,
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

            _logger.LogWarning("Comment {CommentId} on story {JournalId} reported ({Reason}).", commentId, id, reason);
            await _moderation.ReportedAsync("comment", reason, userId.Value, comment.Body);

            return Ok(new { message = "Thanks, we'll take a look." });
        }

        // ─── Likes ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Toggle like on a journal. Returns liked: true/false. Auth required.
        /// </summary>
        [EnableRateLimiting(RateLimits.Likes)]
        [HttpPost("{id}/like")]
        [Authorize]
        public async Task<IActionResult> ToggleLike(Guid id)
        {
            var journal = await _dbContext.Journals.FirstOrDefaultAsync(j => j.Id == id);
            if (journal == null || journal.Status != "published" || journal.Visibility != "public")
                return NotFound("Journal not found.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var existing = await _dbContext.JournalLikes
                .FirstOrDefaultAsync(l => l.JournalId == id && l.UserId == userId.Value);

            if (existing != null)
            {
                // Unlike
                _dbContext.JournalLikes.Remove(existing);
                if (journal.LikesCount > 0)
                    journal.LikesCount--;

                await _dbContext.SaveChangesAsync();
                await _notifier.UnlikedAsync(id, userId.Value);
                return Ok(new { liked = false, likesCount = journal.LikesCount });
            }
            else
            {
                // Like
                _dbContext.JournalLikes.Add(new JournalLike
                {
                    Id = Guid.NewGuid(),
                    JournalId = id,
                    UserId = userId.Value,
                    CreatedAt = DateTime.UtcNow
                });
                journal.LikesCount++;

                await _dbContext.SaveChangesAsync();
                await _notifier.LikedAsync(journal, userId.Value);
                return Ok(new { liked = true, likesCount = journal.LikesCount });
            }
        }

        // How many likers the story page names ("Liked by A, B and 6 others").
        private const int LikedByPreview = 3;
        // The full likes list shows at most this many (newest first).
        private const int LikesListLimit = 200;

        /// <summary>
        /// Everyone who liked a story, most recent first (the latest LikesListLimit):
        /// the list behind "Liked by …". Same visibility as the story itself; people
        /// you blocked and suspended accounts are left out. No auth required.
        /// </summary>
        [HttpGet("{id}/likes")]
        public async Task<IActionResult> GetLikes(Guid id)
        {
            var journal = await _dbContext.Journals
                .AsNoTracking()
                .Where(j => j.Id == id)
                .Select(j => new { j.UserId, j.Status, j.Visibility, AuthorActive = j.User.IsActive })
                .FirstOrDefaultAsync();
            if (journal == null)
                return NotFound("Journal not found.");

            var userId = await GetCurrentUserId();
            if (journal.Status != "published" || journal.Visibility != "public" || !journal.AuthorActive)
            {
                if (userId == null || journal.UserId != userId.Value)
                    return NotFound("Journal not found.");
            }
            var (blockedUsers, _) = await ExclusionsFor(userId);
            if (blockedUsers.Contains(journal.UserId))
                return NotFound("Journal not found.");

            var likers = await _dbContext.JournalLikes
                .AsNoTracking()
                .Where(l => l.JournalId == id && l.User.IsActive && !blockedUsers.Contains(l.UserId))
                .OrderByDescending(l => l.CreatedAt)
                .Take(LikesListLimit)
                .Select(l => new { l.User.Id, l.User.Name, l.User.PhotoUrl, LikedAt = l.CreatedAt })
                .ToListAsync();

            return Ok(likers);
        }

        /// <summary>
        /// Check if the current user has liked a journal. Auth required.
        /// </summary>
        [HttpGet("{id}/like")]
        [Authorize]
        public async Task<IActionResult> GetLikeStatus(Guid id)
        {
            var journal = await _dbContext.Journals.FirstOrDefaultAsync(j => j.Id == id);
            if (journal == null)
                return NotFound("Journal not found.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var liked = await _dbContext.JournalLikes
                .AnyAsync(l => l.JournalId == id && l.UserId == userId.Value);

            return Ok(new { liked, likesCount = journal.LikesCount });
        }
    }
}
