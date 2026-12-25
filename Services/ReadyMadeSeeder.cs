#nullable enable
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Adds Wayraa's ready-made trips (Data/ready-made-trips.json) once the
    /// server has started: each trip not there yet (by name) is made, owned by
    /// the Wayraa account below, with its public link on. The plan of a trip
    /// already there is left as it is: to change it, delete the trip (it's
    /// then made again from the file at the next start). Its idea (photos,
    /// best time, pace, travel between stops, the days' titles and photos)
    /// is written from the file at every start, so those changes need nothing.
    ///
    /// Each stop is matched to its Google place with an IDs-only Text Search
    /// (free), which gives its photo, map and weather. Plan items that are a
    /// real place ("place" in the file) are matched once too (Text Search with
    /// location: the day's map) and saved as the trip's places, so a copy has
    /// them as real saved places. Trips added before an item had its place
    /// get it at the next start. Stays and the rest are written out.
    /// </summary>
    public class ReadyMadeSeeder : BackgroundService
    {
        /// <summary>The account that owns the ready-made trips: not a person, never signs in.</summary>
        public const string OwnerFirebaseId = "wayraa:ready-made";

        // The days are counted from here (people see "Day 1", not the date).
        private static readonly DateTime FirstDay = new(2027, 1, 4, 0, 0, 0, DateTimeKind.Utc);

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

        private readonly IServiceProvider _services;
        private readonly GooglePlacesClient _places;
        private readonly IWebHostEnvironment _env;
        private readonly IConfiguration _config;
        private readonly ILogger<ReadyMadeSeeder> _logger;
        private readonly IMemoryCache _cache;

        public ReadyMadeSeeder(IServiceProvider services, GooglePlacesClient places, IWebHostEnvironment env,
            IConfiguration config, ILogger<ReadyMadeSeeder> logger, IMemoryCache cache)
        {
            _services = services;
            _places = places;
            _env = env;
            _config = config;
            _logger = logger;
            _cache = cache;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (_config.GetValue("ReadyMade:Seed", true) == false) return;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                var path = Path.Combine(_env.ContentRootPath, "Data", "ready-made-trips.json");
                if (!File.Exists(path)) return;
                var plans = JsonSerializer.Deserialize<List<PlanDto>>(await File.ReadAllTextAsync(path, stoppingToken), Json) ?? new();

                using var scope = _services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var owner = await OwnerAsync(db, stoppingToken);
                var have = await db.Trips.Where(t => t.UserId == owner.Id).ToListAsync(stoppingToken);

                // The ideas of trips already there, kept in step with the file.
                foreach (var trip in have)
                {
                    var plan = plans.FirstOrDefault(p => p.Name == trip.Name);
                    if (plan == null) continue;
                    var json = IdeaOf(plan).ToJson();
                    if (trip.IdeaJson != json) { trip.IdeaJson = json; trip.UpdatedAt = DateTime.UtcNow; }
                }
                await db.SaveChangesAsync(stoppingToken);

                // Plan items given a place since their trip was added: linked now.
                foreach (var trip in have)
                {
                    var plan = plans.FirstOrDefault(p => p.Name == trip.Name);
                    if (plan == null) continue;
                    try { await LinkPlacesAsync(db, trip.Id, plan, stoppingToken); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        db.ChangeTracker.Clear();
                        _logger.LogWarning(ex, "Couldn't link the places of the ready-made trip {Name}", plan.Name);
                    }
                }

                var names = have.Select(t => t.Name).ToHashSet();
                foreach (var plan in plans.Where(p => !names.Contains(p.Name)))
                {
                    try
                    {
                        await AddAsync(db, owner.Id, plan, stoppingToken);
                        _logger.LogInformation("Added the ready-made trip {Name}", plan.Name);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        db.ChangeTracker.Clear();
                        _logger.LogWarning(ex, "Couldn't add the ready-made trip {Name}", plan.Name);
                    }
                }

                // Lists asked for while the trips were being added are out of date:
                // the next request reads them again (Explore, /trips, the sitemap).
                _cache.Remove(Controllers.ReadyMadeTripsController.ListCacheKey);
                _cache.Remove(Controllers.PublicTripsController.IdeaLinksCacheKey);
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Ready-made trips weren't added; they're tried again at the next start.");
            }
        }

        private static async Task<User> OwnerAsync(AppDbContext db, CancellationToken ct)
        {
            var owner = await db.Users.FirstOrDefaultAsync(u => u.FirebaseId == OwnerFirebaseId, ct);
            if (owner != null) return owner;
            owner = new User
            {
                Id = Guid.NewGuid(),
                FirebaseId = OwnerFirebaseId,
                Name = "Wayraa",
                Email = "ready-made@wayraa.com",
                Role = "User",
                CreatedAt = DateTime.UtcNow,
            };
            db.Users.Add(owner);
            await db.SaveChangesAsync(ct);
            return owner;
        }

        private async Task AddAsync(AppDbContext db, Guid ownerId, PlanDto plan, CancellationToken ct)
        {
            var nights = plan.Stops.Sum(s => s.Nights);
            var trip = new Trip
            {
                Id = Guid.NewGuid(),
                UserId = ownerId,
                Name = plan.Name,
                Description = plan.Description,
                StartDate = FirstDay,
                EndDate = FirstDay.AddDays(nights),
                TravelersCount = 2,
                Currency = "INR",
                IsReadyMade = true,
                IdeaJson = IdeaOf(plan).ToJson(),
                PublicShareId = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            db.Trips.Add(trip);
            db.TripMembers.Add(new TripMember
            {
                Id = Guid.NewGuid(),
                TripId = trip.Id,
                UserId = ownerId,
                Role = "owner",
                JoinedAt = DateTime.UtcNow,
            });

            // Stops, one after another: a stop's last day is the next one's first.
            var stops = new List<TripDestination>();
            var stays = new List<TripPlace>();
            var day = 0;
            for (var i = 0; i < plan.Stops.Count; i++)
            {
                var s = plan.Stops[i];
                var found = await _places.SearchTextAsync(s.Query, "id", null, null, ct, pageSize: 1);
                var placeId = found.Places.FirstOrDefault()?.Id
                    ?? throw new InvalidOperationException($"No Google place for \"{s.Query}\".");
                var stop = new TripDestination
                {
                    Id = Guid.NewGuid(),
                    TripId = trip.Id,
                    GooglePlaceId = placeId,
                    Name = s.Name,
                    Order = i,
                    StartDate = FirstDay.AddDays(day),
                    EndDate = FirstDay.AddDays(day + s.Nights),
                    CreatedAt = DateTime.UtcNow.AddSeconds(i),
                };
                db.TripDestinations.Add(stop);
                stops.Add(stop);

                if (s.Stay != null && s.Nights > 0)
                {
                    var stay = new TripPlace
                    {
                        Id = Guid.NewGuid(),
                        TripDestinationId = stop.Id,
                        PlaceId = "",
                        PlaceName = s.Stay.Name,
                        Notes = s.Stay.Notes,
                        Category = "stay",
                        IsCustom = true,
                        CheckIn = stop.StartDate,
                        CheckOut = stop.EndDate,
                        CheckInTime = StayItinerary.CleanTime(s.Stay.CheckInTime) ?? "14:00",
                        CheckOutTime = StayItinerary.CleanTime(s.Stay.CheckOutTime) ?? "11:00",
                        CreatedAt = DateTime.UtcNow,
                    };
                    db.TripPlaces.Add(stay);
                    stays.Add(stay);
                }
                day += s.Nights;
            }
            trip.PrimaryDestinationId = stops[0].Id;
            trip.PrimaryDestination = stops[0].Name;

            // The day plans.
            for (var d = 0; d < plan.Days.Count; d++)
            {
                var plannedDay = plan.Days[d];
                var stop = stops[Math.Clamp(plannedDay.Stop, 0, stops.Count - 1)];
                var order = new Dictionary<string, int>();
                foreach (var item in plannedDay.Items)
                {
                    var slot = item.Slot is "morning" or "afternoon" or "evening" ? item.Slot : "anytime";
                    order[slot] = order.GetValueOrDefault(slot) + 1;
                    db.ItineraryItems.Add(new ItineraryItem
                    {
                        Id = Guid.NewGuid(),
                        TripId = trip.Id,
                        DestinationId = stop.Id,
                        Title = item.Title.Length > 200 ? item.Title[..200] : item.Title,
                        Category = item.Category is "food" or "activity" or "transport" ? item.Category : "custom",
                        ScheduledDate = FirstDay.AddDays(d),
                        StartTime = StayItinerary.CleanTime(item.Time),
                        EndTime = StayItinerary.CleanTime(item.EndTime),
                        Notes = item.Notes,
                        Slot = slot,
                        SortOrder = order[slot],
                        CreatedAt = DateTime.UtcNow,
                    });
                }
            }

            await db.SaveChangesAsync(ct);
            // Check-in and check-out on the days, as for any stay.
            foreach (var stay in stays) await StayItinerary.SyncAsync(db, stay, trip.Id);
            await db.SaveChangesAsync(ct);
            await LinkPlacesAsync(db, trip.Id, plan, ct);
        }

        /// <summary>
        /// Each plan item with a place and none yet: its Google place (id, name,
        /// location) saved as one of the trip's places at the item's stop, and
        /// the item linked to it. Items are found by day and title.
        /// </summary>
        private async Task LinkPlacesAsync(AppDbContext db, Guid tripId, PlanDto plan, CancellationToken ct)
        {
            var wanted = plan.Days
                .SelectMany((day, d) => day.Items.Where(i => !string.IsNullOrWhiteSpace(i.Place))
                    .Select(i => (Date: FirstDay.AddDays(d), i.Title, Query: i.Place!)))
                .ToList();
            if (wanted.Count == 0) return;

            var items = await db.ItineraryItems
                .Where(i => i.TripId == tripId && i.TripPlaceId == null && i.StayRole == null)
                .ToListAsync(ct);
            var linked = 0;
            foreach (var w in wanted)
            {
                var item = items.FirstOrDefault(i => i.ScheduledDate.Date == w.Date.Date && i.Title == w.Title);
                if (item == null) continue;
                var found = (await _places.SearchTextAsync(w.Query, "id,displayName,location", null, null, ct, pageSize: 1))
                    .Places.FirstOrDefault();
                if (found?.Id == null || found.Location == null)
                {
                    _logger.LogWarning("No Google place for \"{Query}\" ({Trip})", w.Query, plan.Name);
                    continue;
                }
                var place = new TripPlace
                {
                    Id = Guid.NewGuid(),
                    TripDestinationId = item.DestinationId,
                    PlaceId = found.Id,
                    PlaceName = found.DisplayName?.Text ?? item.Title,
                    Category = item.Category == "food" ? "food" : "activity",
                    Latitude = found.Location.Latitude,
                    Longitude = found.Location.Longitude,
                    CoordinatesAt = DateTime.UtcNow,
                    CreatedAt = DateTime.UtcNow,
                };
                db.TripPlaces.Add(place);
                item.TripPlaceId = place.Id;
                linked++;
            }
            if (linked > 0)
            {
                await db.SaveChangesAsync(ct);
                _logger.LogInformation("Linked {Count} places in the ready-made trip {Name}", linked, plan.Name);
            }
        }

        private static TripIdea IdeaOf(PlanDto plan) => new()
        {
            BestTime = plan.BestTime,
            Pace = plan.Pace,
            Cost = plan.Cost is { Min: > 0 } c ? c : null,
            Photos = plan.Photos.Where(p => !string.IsNullOrWhiteSpace(p.Url)).ToList(),
            Legs = plan.Stops.Select(s => s.GetThere).ToList(),
            Days = plan.Days.Select(d => new TripIdeaDay
            {
                Title = d.Title,
                Summary = d.Summary,
                Photo = string.IsNullOrWhiteSpace(d.Photo?.Url) ? null : d.Photo,
            }).ToList(),
        };

        private sealed class PlanDto
        {
            public string Name { get; set; } = "";
            public string? Description { get; set; }
            public string? BestTime { get; set; }
            public string? Pace { get; set; }
            public TripIdeaCost? Cost { get; set; }
            public List<TripIdeaPhoto> Photos { get; set; } = new();
            public List<StopDto> Stops { get; set; } = new();
            public List<DayDto> Days { get; set; } = new();
        }

        private sealed class StopDto
        {
            /// <summary>What to search Google for, e.g. "Manali, Himachal Pradesh".</summary>
            public string Query { get; set; } = "";
            public string Name { get; set; } = "";
            public int Nights { get; set; }
            /// <summary>From the stop before: "3 h drive". None for the first.</summary>
            public string? GetThere { get; set; }
            public StayDto? Stay { get; set; }
        }

        private sealed class StayDto
        {
            public string Name { get; set; } = "";
            public string? Notes { get; set; }
            public string? CheckInTime { get; set; }
            public string? CheckOutTime { get; set; }
        }

        private sealed class DayDto
        {
            /// <summary>Which stop (0 = the first) the day is at.</summary>
            public int Stop { get; set; }
            public string? Title { get; set; }
            public string? Summary { get; set; }
            public TripIdeaPhoto? Photo { get; set; }
            public List<ItemDto> Items { get; set; } = new();
        }

        private sealed class ItemDto
        {
            public string Slot { get; set; } = "anytime";
            public string? Time { get; set; }
            public string? EndTime { get; set; }
            public string Title { get; set; } = "";
            public string Category { get; set; } = "custom";
            public string? Notes { get; set; }
            /// <summary>A real place to search Google for ("Fort Aguada, Goa"): shown on the day's map.</summary>
            public string? Place { get; set; }
        }
    }
}
