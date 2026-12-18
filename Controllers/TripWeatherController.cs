#nullable enable
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Services;

namespace TheWanderLustWebAPI.Controllers
{
    /// <summary>
    /// Weather for a trip's stops, for the itinerary's day card. Only asked of
    /// Google when it can help: a stop being visited now (today's sky) or in
    /// the next 10 days (Google's forecast reach). Anything else gets nothing,
    /// and costs nothing.
    /// </summary>
    [ApiController]
    [Route("api/trips/{tripId}/weather")]
    [Authorize]
    public class TripWeatherController : ControllerBase
    {
        private const int ForecastDays = 10;
        private const int MaxStops = 6;

        private readonly AppDbContext _dbContext;
        private readonly WeatherService _weather;

        public TripWeatherController(AppDbContext dbContext, WeatherService weather)
        {
            _dbContext = dbContext;
            _weather = weather;
        }

        /// <summary>
        /// { destinations: [{ destinationId, timeZone, forecastAt, now?, days:
        /// [{ date, sky, text, nightSky, high, low, rainChance, sunrise, sunset }] }] }
        /// forecastAt / now.fetchedAt: when Google sent it (Google limits keeping it).
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> Get(Guid tripId, CancellationToken ct)
        {
            var firebaseUid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(firebaseUid)) return Unauthorized();
            var userId = await _dbContext.Users.Where(u => u.FirebaseId == firebaseUid).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
            if (userId == null) return Unauthorized();
            var isMember = await _dbContext.TripMembers.AnyAsync(m => m.TripId == tripId && m.UserId == userId, ct);
            if (!isMember) return NotFound("Trip not found.");

            return Ok(new { destinations = await ForTripAsync(_dbContext, _weather, tripId, ct) });
        }

        /// <summary>
        /// The weather list for a trip (see Get), for members here and for its
        /// public link (PublicTripsController). Asks Google only as Get says.
        /// </summary>
        internal static async Task<List<object>> ForTripAsync(AppDbContext db, WeatherService weather, Guid tripId, CancellationToken ct)
        {
            var trip = await db.Trips
                .Where(t => t.Id == tripId)
                .Select(t => new
                {
                    t.StartDate,
                    t.EndDate,
                    Stops = t.Destinations
                        .OrderBy(d => d.Order)
                        .Select(d => new { d.Id, d.Latitude, d.Longitude, d.StartDate, d.EndDate })
                        .ToList(),
                })
                .FirstOrDefaultAsync(ct);
            if (trip == null || !weather.Enabled || trip.StartDate == null || trip.EndDate == null)
                return new List<object>();

            // A day either side: the places' own dates can differ from UTC's.
            var today = DateTime.UtcNow.Date;
            var from = today.AddDays(-1);
            var to = today.AddDays(ForecastDays - 1);

            var result = new List<object>();
            foreach (var stop in trip.Stops)
            {
                if (result.Count >= MaxStops) break;
                if (stop.Latitude is not double lat || stop.Longitude is not double lng) continue;
                var start = (stop.StartDate ?? trip.StartDate).Value.Date;
                var end = (stop.EndDate ?? trip.EndDate).Value.Date;
                if (end < from || start > to) continue;

                var forecast = await weather.GetForecastAsync(lat, lng, ct);
                // "Now" only while someone is there.
                var here = start <= today.AddDays(1) && end >= from;
                var now = here ? await weather.GetNowAsync(lat, lng, ct) : null;
                if (forecast == null && now == null) continue;

                result.Add(new
                {
                    destinationId = stop.Id,
                    timeZone = forecast?.TimeZone,
                    forecastAt = forecast?.FetchedAt,
                    now,
                    days = forecast?.Days ?? new List<WeatherDay>(),
                });
            }

            return result;
        }
    }
}
