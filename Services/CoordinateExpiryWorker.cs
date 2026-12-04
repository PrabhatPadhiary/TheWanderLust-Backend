#nullable enable
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Once a day, deletes saved coordinates older than the 30 days Google
    /// allows. Opening the trip or story looks them up again (PlaceCoordinates).
    /// Places typed in by hand have no Google id and are left alone.
    /// </summary>
    public class CoordinateExpiryWorker : BackgroundService
    {
        private static readonly TimeSpan Every = TimeSpan.FromDays(1);
        private static readonly TimeSpan RetryAfterError = TimeSpan.FromHours(1);

        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<CoordinateExpiryWorker> _logger;

        public CoordinateExpiryWorker(IServiceScopeFactory scopes, ILogger<CoordinateExpiryWorker> logger)
        {
            _scopes = scopes;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var sleep = Every;
                try
                {
                    await ExpireAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Deleting old coordinates failed; will retry");
                    sleep = RetryAfterError;
                }

                try
                {
                    await Task.Delay(sleep, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task ExpireAsync(CancellationToken ct)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
            var cutoff = now - PlaceCoordinates.MaxAge;

            // Saved without a date (by an older version): their 30 days start now.
            await db.TripDestinations.Where(p => p.Latitude != null && p.CoordinatesAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.CoordinatesAt, now), ct);
            await db.TripPlaces.Where(p => p.Latitude != null && p.CoordinatesAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.CoordinatesAt, now), ct);
            await db.JournalPlaces.Where(p => p.Latitude != null && p.CoordinatesAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.CoordinatesAt, now), ct);

            // CoordinatesAt goes too: null means "look it up when it's opened".
            var deleted = await db.TripDestinations
                .Where(p => p.Latitude != null && p.CoordinatesAt < cutoff && p.GooglePlaceId != null && p.GooglePlaceId != "")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Latitude, (double?)null)
                    .SetProperty(p => p.Longitude, (double?)null)
                    .SetProperty(p => p.CoordinatesAt, (DateTime?)null), ct);
            deleted += await db.TripPlaces
                .Where(p => p.Latitude != null && p.CoordinatesAt < cutoff && p.PlaceId != null && p.PlaceId != "")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Latitude, (double?)null)
                    .SetProperty(p => p.Longitude, (double?)null)
                    .SetProperty(p => p.CoordinatesAt, (DateTime?)null), ct);
            deleted += await db.JournalPlaces
                .Where(p => p.Latitude != null && p.CoordinatesAt < cutoff && p.GooglePlaceId != null && p.GooglePlaceId != "")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Latitude, (double?)null)
                    .SetProperty(p => p.Longitude, (double?)null)
                    .SetProperty(p => p.CoordinatesAt, (DateTime?)null), ct);
            if (deleted > 0)
                _logger.LogInformation("Deleted {Count} coordinates older than 30 days", deleted);
        }
    }
}
