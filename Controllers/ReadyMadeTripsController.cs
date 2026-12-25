#nullable enable
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;
using TheWanderLustWebAPI.Services;

namespace TheWanderLustWebAPI.Controllers
{
    /// <summary>
    /// Trip ideas (ready-made trips): full plans, every day planned, that anyone can look
    /// at (through the trip's public link) and follow. Wayraa makes them
    /// (Data/ready-made-trips.json, added by ReadyMadeSeeder).
    /// </summary>
    [ApiController]
    public class ReadyMadeTripsController : ControllerBase
    {
        // All of them (the app and website order and filter them): a safety cap only.
        private const int MaxListed = 200;
        internal const string ListCacheKey = "ready-made:list";
        private static readonly TimeSpan ListFor = TimeSpan.FromMinutes(5);

        private readonly AppDbContext _dbContext;
        private readonly IMemoryCache _cache;

        public ReadyMadeTripsController(AppDbContext dbContext, IMemoryCache cache)
        {
            _dbContext = dbContext;
            _cache = cache;
        }

        /// <summary>
        /// The ready-made trips, as cards for Explore: most copied first, then
        /// newest. Each opens with its shareId (api/public/trips/{shareId}).
        /// </summary>
        [HttpGet("api/public/ready-made-trips")]
        [AllowAnonymous]
        public async Task<IActionResult> List(CancellationToken ct)
        {
            if (!_cache.TryGetValue(ListCacheKey, out List<Trip>? trips) || trips == null)
            {
                trips = await _dbContext.Trips
                    .Include(t => t.Destinations)
                    .AsNoTracking()
                    .Where(t => t.IsReadyMade && t.PublicShareId != null)
                    .OrderByDescending(t => t.ReadyMadeCopies).ThenByDescending(t => t.CreatedAt)
                    .Take(MaxListed)
                    .ToListAsync(ct);
                _cache.Set(ListCacheKey, trips, ListFor);
            }

            // Photo links depend on the request's host, so they're built per request.
            return Ok(trips.Select(t =>
            {
                var stops = t.Destinations.OrderBy(d => d.Order).ThenBy(d => d.CreatedAt).ToList();
                var idea = TripIdea.Parse(t.IdeaJson);
                return new
                {
                    ShareId = t.PublicShareId,
                    // Its page on the website: wayraa.com/trips/<slug>.
                    Slug = TripIdeaSlug.For(t.Name),
                    t.Name,
                    t.Description,
                    Days = DayCount(t),
                    Stops = stops.Select(d => d.Name),
                    // Its stops' Google places: a destination's page shows the ideas that go there.
                    StopPlaceIds = stops.Select(d => d.GooglePlaceId).Distinct(),
                    // Our own photo; the main stop's Google photo only if there's none.
                    CoverPhotoUrl = idea?.Photos.FirstOrDefault()?.Url ?? PlacePhotoLinks.Cover(Request, t),
                    BestTime = idea?.BestTime,
                    Cost = idea?.Cost,
                    Copies = t.ReadyMadeCopies,
                };
            }));
        }

        internal static int? DayCount(Trip trip)
        {
            if (trip.StartDate == null || trip.EndDate == null) return null;
            var days = (trip.EndDate.Value.Date - trip.StartDate.Value.Date).Days + 1;
            return days < 1 ? null : days;
        }
    }
}
