#nullable enable
using Microsoft.EntityFrameworkCore;
using System.Linq.Expressions;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Keeps saved places' coordinates within Google's 30 days. They're looked
    /// up again when someone opens the trip or story and they're missing or
    /// nearly too old; ones nobody opens are deleted by CoordinateExpiryWorker.
    /// So only places people still look at cost a request, once a month.
    /// </summary>
    public class PlaceCoordinates
    {
        public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
        private static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(25);

        private readonly AppDbContext _dbContext;
        private readonly IGooglePlacesService _places;
        private readonly ILogger<PlaceCoordinates> _logger;

        public PlaceCoordinates(AppDbContext dbContext, IGooglePlacesService places, ILogger<PlaceCoordinates> logger)
        {
            _dbContext = dbContext;
            _places = places;
            _logger = logger;
        }

        private static bool IsDue(IPlaceCoordinates p, DateTime now)
        {
            if (string.IsNullOrWhiteSpace(p.GoogleId)) return false;
            // Missing and never asked for (or long ago), or getting old. Ones
            // without a date were just saved by an older version: not yet due.
            if (p.Latitude == null || p.Longitude == null)
                return p.CoordinatesAt == null || p.CoordinatesAt < now - MaxAge;
            return p.CoordinatesAt < now - RefreshAfter;
        }

        /// <summary>
        /// Looks up the coordinates that are due, for at most <paramref name="max"/>
        /// places (the rest next time). True if any row changed; the caller saves.
        /// A failed lookup leaves its row as it was.
        /// </summary>
        public async Task<bool> FillAsync(IEnumerable<IPlaceCoordinates> rows, int max, CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;
            var due = rows.Where(r => IsDue(r, now)).GroupBy(r => r.GoogleId!).Take(max).ToList();
            if (due.Count == 0) return false;

            // A few at a time; rows are only touched afterwards.
            using var gate = new SemaphoreSlim(4);
            var found = await Task.WhenAll(due.Select(async group =>
            {
                await gate.WaitAsync(cancellationToken);
                try { return await _places.GetPlaceCoordinates(group.Key, cancellationToken); }
                finally { gate.Release(); }
            }));

            var changed = false;
            for (var i = 0; i < due.Count; i++)
            {
                if (found[i] == null) continue;
                foreach (var row in due[i])
                {
                    row.Latitude = found[i]!.Latitude;
                    row.Longitude = found[i]!.Longitude;
                    row.CoordinatesAt = now;
                    changed = true;
                }
            }
            return changed;
        }

        /// <summary>FillAsync for rows just loaded from the database, saved here. Never fails the request.</summary>
        public async Task RefreshAsync(IEnumerable<IPlaceCoordinates> rows, int max, CancellationToken cancellationToken = default)
        {
            try
            {
                if (await FillAsync(rows, max, cancellationToken))
                    await _dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Couldn't refresh coordinates");
            }
        }

        /// <summary>The same for the places of some stories, before they're read.</summary>
        public async Task RefreshStoriesAsync(Expression<Func<JournalPlace, bool>> which, int max, CancellationToken cancellationToken = default)
        {
            var asked = DateTime.UtcNow - MaxAge;
            var old = DateTime.UtcNow - RefreshAfter;
            try
            {
                var rows = await _dbContext.JournalPlaces
                    .Where(which)
                    .Where(p => p.GooglePlaceId != null && p.GooglePlaceId != "")
                    .Where(p => p.Latitude == null || p.Longitude == null
                        ? p.CoordinatesAt == null || p.CoordinatesAt < asked
                        : p.CoordinatesAt < old)
                    .OrderBy(p => p.Id)
                    .Take(max)
                    .ToListAsync(cancellationToken);
                await RefreshAsync(rows, max, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Couldn't refresh story coordinates");
            }
        }
    }
}
