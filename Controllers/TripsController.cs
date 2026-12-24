using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Models;
using TheWanderLustWebAPI.Models.Dtos;
using TheWanderLustWebAPI.Services;

namespace TheWanderLustWebAPI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class TripsController : ControllerBase
    {
        private readonly AppDbContext _dbContext;
        private readonly PlaceCoordinates _coordinates;
        private readonly ILogger<TripsController> _logger;

        public TripsController(AppDbContext dbContext, PlaceCoordinates coordinates, ILogger<TripsController> logger)
        {
            _dbContext = dbContext;
            _coordinates = coordinates;
            _logger = logger;
        }

        // Coordinates looked up again per request, at most (see PlaceCoordinates).
        private const int RefreshPerList = 10;
        private const int RefreshPerTrip = 20;

        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var trips = await _dbContext.Trips
                .Include(t => t.Destinations)
                    .ThenInclude(d => d.Places)
                .Include(t => t.Members)
                    .ThenInclude(m => m.User)
                .Where(t => t.UserId == userId.Value
                    || t.Members.Any(m => m.UserId == userId.Value))
                .OrderByDescending(t => t.StartDate)
                .ToListAsync();
            await _coordinates.RefreshAsync(
                trips.Where(t => t.Status != "completed").SelectMany(t => t.Destinations), RefreshPerList, HttpContext.RequestAborted);

            // Progress for each trip's card ("2 days unplanned", "Packing 4/20",
            // "₹8,400 of ₹20,000 spent"): a few narrow queries, summed here.
            var tripIds = trips.Select(t => t.Id).ToList();
            var planDays = (await _dbContext.ItineraryItems
                    .Where(i => tripIds.Contains(i.TripId))
                    .Select(i => new { i.TripId, i.ScheduledDate })
                    .ToListAsync())
                .GroupBy(i => i.TripId)
                .ToDictionary(g => g.Key, g => (Days: g.Select(i => i.ScheduledDate.Date).Distinct().Count(), Items: g.Count()));
            var checklist = (await _dbContext.TripChecklistItems
                    .Where(c => tripIds.Contains(c.TripId))
                    .Select(c => new { c.TripId, c.Category, c.IsCompleted })
                    .ToListAsync())
                .GroupBy(c => c.TripId)
                .ToDictionary(g => g.Key, g => g.ToList());
            var spent = await _dbContext.TripExpenses
                .Where(e => tripIds.Contains(e.TripId))
                .GroupBy(e => e.TripId)
                .Select(g => new { TripId = g.Key, Total = g.Sum(e => e.Amount) })
                .ToDictionaryAsync(x => x.TripId, x => x.Total);

            // Agency trips: the agency's name, for "By <agency>" on customers' cards.
            var agencyOwnerIds = trips.Where(t => t.IsAgencyTrip).Select(t => t.UserId).Distinct().ToList();
            var agencyNames = agencyOwnerIds.Count == 0
                ? new Dictionary<Guid, string>()
                : await _dbContext.AgencyProfiles
                    .Where(a => agencyOwnerIds.Contains(a.UserId))
                    .ToDictionaryAsync(a => a.UserId, a => a.Name);

            var result = trips.Select(t => new
            {
                t.Id,
                t.Name,
                t.Description,
                t.StartDate,
                t.EndDate,
                CoverPhotoUrl = PlacePhotoLinks.Cover(Request, t),
                t.TravelersCount,
                t.PrimaryDestination,
                t.TotalBudget,
                t.Currency,
                t.Status,
                t.CreatedAt,
                t.IsAgencyTrip,
                AgencyName = t.IsAgencyTrip && agencyNames.TryGetValue(t.UserId, out var agencyName) ? agencyName : null,
                // Google place id of the trip's first destination, so clients can
                // load its photo directly from /Destinations/place-photo.
                // The primary stop (else the first stop, on older trips).
                PrimaryPlaceId = t.PrimaryDestinationId != null
                    ? t.Destinations.Where(d => d.Id == t.PrimaryDestinationId).Select(d => d.GooglePlaceId).FirstOrDefault()
                    : t.Destinations.OrderBy(d => d.Order).ThenBy(d => d.CreatedAt).Select(d => d.GooglePlaceId).FirstOrDefault(),
                // The same stop's name and location (Home's "Things to book for your trip").
                PrimaryStop = (t.PrimaryDestinationId != null
                        ? t.Destinations.Where(d => d.Id == t.PrimaryDestinationId)
                        : t.Destinations.OrderBy(d => d.Order).ThenBy(d => d.CreatedAt))
                    .Where(d => d.Latitude != null && d.Longitude != null)
                    .Select(d => new { d.Name, d.Latitude, d.Longitude })
                    .FirstOrDefault(),
                PlaceIds = t.Destinations
                    .SelectMany(d => d.Places)
                    .Select(p => p.PlaceId)
                    .ToList(),
                // Where each stop is, so "Add to trip" can list trips near a
                // place first and notice a place far from every stop.
                // Also each stop's name and dates (in route order), so Home can
                // show tours for the stop you're at during a trip.
                Stops = t.Destinations
                    .Where(d => d.Latitude != null && d.Longitude != null)
                    .OrderBy(d => d.Order).ThenBy(d => d.CreatedAt)
                    .Select(d => new { d.Latitude, d.Longitude, d.Name, d.StartDate, d.EndDate })
                    .ToList(),
                // Small member summary for list cards (avatars): the total, plus
                // the first few names with the owner first. Full member details
                // stay on GET /api/Trips/{id}.
                MemberCount = t.Members.Count,
                // The signed-in user's role on this trip (owner | member | viewer),
                // so clients can hide edit actions the server would reject.
                MyRole = t.Members.Where(m => m.UserId == userId.Value)
                    .Select(m => m.Role).FirstOrDefault()
                    ?? (t.UserId == userId.Value ? "owner" : null),
                Members = t.Members
                    .OrderByDescending(m => m.Role == "owner")
                    .ThenBy(m => m.JoinedAt)
                    .Take(3)
                    .Select(m => new { m.UserId, Name = m.User?.Name, PhotoUrl = m.User?.PhotoUrl })
                    .ToList(),
                Summary = new
                {
                    PlannedDays = planDays.TryGetValue(t.Id, out var plan) ? plan.Days : 0,
                    ItineraryItems = planDays.TryGetValue(t.Id, out var plan2) ? plan2.Items : 0,
                    ChecklistTotal = checklist.TryGetValue(t.Id, out var list) ? list.Count : 0,
                    ChecklistDone = checklist.TryGetValue(t.Id, out var list2) ? list2.Count(c => c.IsCompleted) : 0,
                    PackingTotal = checklist.TryGetValue(t.Id, out var list3) ? list3.Count(c => c.Category == "packing") : 0,
                    PackingDone = checklist.TryGetValue(t.Id, out var list4) ? list4.Count(c => c.Category == "packing" && c.IsCompleted) : 0,
                    Spent = spent.TryGetValue(t.Id, out var total) ? total : 0m,
                }
            });

            return Ok(result);
        }

        [HttpGet("by-destination/{googlePlaceId}")]
        public async Task<IActionResult> GetByDestination(string googlePlaceId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var trips = await _dbContext.Trips
                .Include(t => t.Destinations)
                .Where(t => t.UserId == userId.Value
                    && t.Destinations.Any(d => d.GooglePlaceId == googlePlaceId))
                .OrderByDescending(t => t.CreatedAt)
                .ToListAsync();

            var trip = trips.FirstOrDefault(t => t.Status != "completed");

            if (trip == null)
                return NotFound();

            return Ok(new
            {
                trip.Id,
                trip.Name,
                trip.StartDate,
                trip.EndDate,
                trip.Status,
                trip.PrimaryDestination,
                trip.TravelersCount
            });
        }

        [HttpGet("{id}")]
        public async Task<IActionResult> GetById(Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var trip = await _dbContext.Trips
                .Include(t => t.Destinations)
                    .ThenInclude(d => d.Places)
                .Include(t => t.Members)
                    .ThenInclude(m => m.User)
                .FirstOrDefaultAsync(t => t.Id == id
                    && (t.UserId == userId.Value || t.Members.Any(m => m.UserId == userId.Value)));

            if (trip == null)
                return NotFound("Trip not found.");

            // Stops first (the app needs them for "2.5 km from centre"), then saved spots.
            await _coordinates.RefreshAsync(
                trip.Destinations.Cast<IPlaceCoordinates>().Concat(trip.Destinations.SelectMany(d => d.Places)),
                RefreshPerTrip, HttpContext.RequestAborted);

            return Ok(new
            {
                trip.Id,
                trip.Name,
                trip.Description,
                trip.StartDate,
                trip.EndDate,
                CoverPhotoUrl = PlacePhotoLinks.Cover(Request, trip),
                trip.TravelersCount,
                trip.PrimaryDestination,
                trip.TotalBudget,
                trip.Currency,
                trip.Status,
                trip.CreatedAt,
                trip.IsAgencyTrip,
                // On Explore's "Ready-made trips" (see ReadyMadeTripsController).
                trip.IsReadyMade,
                // Agency trips: price, inclusions, pickup, contacts, terms (null: none yet).
                Package = trip.IsAgencyTrip ? TripPackage.Parse(trip.PackageJson) : null,
                // The agency that made it (agency trips): its card and contact buttons.
                Agency = AgencyController.Card(await AgencyController.ForTripAsync(_dbContext, trip, HttpContext.RequestAborted)),
                PrimaryDestinationId = EffectivePrimaryId(trip),
                MyRole = trip.Members.Where(m => m.UserId == userId.Value)
                    .Select(m => m.Role).FirstOrDefault()
                    ?? (trip.UserId == userId.Value ? "owner" : null),
                Destinations = trip.Destinations.Select(d => new
                {
                    d.Id,
                    d.GooglePlaceId,
                    d.Name,
                    d.Latitude,
                    d.Longitude,
                    PhotoUrl = PlacePhotoLinks.ForPlace(Request, d.GooglePlaceId),
                    d.Order,
                    d.StartDate,
                    d.EndDate,
                    Places = d.Places.Select(p => new
                    {
                        p.Id,
                        p.PlaceId,
                        p.PlaceName,
                        PhotoUrl = p.IsCustom ? null : PlacePhotoLinks.ForPlace(Request, p.PlaceId),
                        p.Category,
                        p.Latitude,
                        p.Longitude,
                        p.Notes,
                        p.CreatedAt,
                        p.IsCustom,
                        p.CheckIn,
                        p.CheckOut,
                        p.CheckInTime,
                        p.CheckOutTime,
                        p.BookingUrl,
                        p.ConfirmationCode
                    })
                }),
                Members = trip.Members.Select(m => new
                {
                    m.UserId,
                    Name = m.User.Name,
                    Email = m.User.Email,
                    PhotoUrl = m.User.PhotoUrl,
                    m.Role,
                    m.JoinedAt
                })
            });
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreateTripDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto?.Name))
                return BadRequest("Trip name is required.");

            if (string.IsNullOrWhiteSpace(dto.Destination?.Name))
                return BadRequest("Destination name is required.");

            if (string.IsNullOrWhiteSpace(dto.Destination?.GooglePlaceId))
                return BadRequest("Destination GooglePlaceId is required.");

            if (dto.StartDate.HasValue && dto.EndDate.HasValue && dto.EndDate < dto.StartDate)
                return BadRequest("End date must be after start date.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var trip = new Trip
            {
                Id = Guid.NewGuid(),
                UserId = userId.Value,
                Name = dto.Name,
                Description = dto.Description,
                StartDate = ToUtc(dto.StartDate),
                EndDate = ToUtc(dto.EndDate),
                CoverPhotoUrl = PlacePhotoLinks.ForStoring(dto.CoverPhotoUrl),
                TravelersCount = dto.TravelersCount,
                PrimaryDestination = dto.PrimaryDestination,
                TotalBudget = dto.TotalBudget,
                Currency = dto.Currency,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            // An agency account's trips are agency trips, with the link to send customers on,
            // unless the app says it's a personal one (personal mode).
            if (dto.IsAgencyTrip != false && await _dbContext.AgencyProfiles.AnyAsync(a => a.UserId == userId.Value))
            {
                trip.IsAgencyTrip = true;
                trip.PublicShareId = Guid.NewGuid();
            }

            _dbContext.Trips.Add(trip);

            // Auto-add creator as trip owner
            var tripMember = new TripMember
            {
                Id = Guid.NewGuid(),
                TripId = trip.Id,
                UserId = userId.Value,
                Role = "owner",
                JoinedAt = DateTime.UtcNow
            };
            _dbContext.TripMembers.Add(tripMember);

            TripDestination? destination = null;
            if (!string.IsNullOrWhiteSpace(dto.Destination.Name))
            {
                destination = new TripDestination
                {
                    Id = Guid.NewGuid(),
                    TripId = trip.Id,
                    GooglePlaceId = dto.Destination.GooglePlaceId,
                    Name = dto.Destination.Name,
                    Latitude = dto.Destination.Latitude,
                    Longitude = dto.Destination.Longitude,
                    Order = dto.Destination.Order,
                    StartDate = ToUtc(dto.Destination.StartDate),
                    EndDate = ToUtc(dto.Destination.EndDate),
                    CreatedAt = DateTime.UtcNow
                };
                await _coordinates.FillAsync(new[] { destination }, 1, HttpContext.RequestAborted);
                _dbContext.TripDestinations.Add(destination);
                trip.PrimaryDestinationId = destination.Id;
            }

            await _dbContext.SaveChangesAsync();

            return CreatedAtAction(nameof(GetById), new { id = trip.Id }, new
            {
                trip.Id,
                trip.Name,
                trip.StartDate,
                trip.EndDate,
                trip.Status,
                Destination = destination == null ? null : new
                {
                    destination.Id,
                    destination.GooglePlaceId,
                    destination.Name,
                    destination.Latitude,
                    destination.Longitude
                }
            });
        }

        [HttpPut("{id}")]
        public async Task<IActionResult> Update(Guid id, [FromBody] UpdateTripDto dto)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner")
                return Forbid();

            var trip = await _dbContext.Trips.FirstOrDefaultAsync(t => t.Id == id);

            if (trip == null)
                return NotFound("Trip not found.");

            if (!string.IsNullOrWhiteSpace(dto.Name))
                trip.Name = dto.Name;

            if (dto.Description != null)
                trip.Description = dto.Description;

            if (dto.StartDate.HasValue)
                trip.StartDate = ToUtc(dto.StartDate);

            if (dto.EndDate.HasValue)
                trip.EndDate = ToUtc(dto.EndDate);

            if (trip.EndDate.HasValue && trip.StartDate.HasValue && trip.EndDate < trip.StartDate)
                return BadRequest("End date must be after start date.");

            if (dto.CoverPhotoUrl != null)
                trip.CoverPhotoUrl = PlacePhotoLinks.ForStoring(dto.CoverPhotoUrl);

            if (dto.TravelersCount.HasValue)
                trip.TravelersCount = dto.TravelersCount.Value;

            if (dto.PrimaryDestination != null)
                trip.PrimaryDestination = dto.PrimaryDestination;

            if (dto.TotalBudget.HasValue)
                trip.TotalBudget = dto.TotalBudget.Value;

            if (dto.Currency != null)
                trip.Currency = dto.Currency;

            trip.UpdatedAt = DateTime.UtcNow;

            await _dbContext.SaveChangesAsync();

            return Ok(new { trip.Id, trip.Name, trip.StartDate, trip.EndDate, trip.Status, trip.TravelersCount });
        }

        [HttpPost("{id}/destinations")]
        public async Task<IActionResult> AddDestination(Guid id, [FromBody] CreateTripDestinationDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto?.Name))
                return BadRequest("Destination name is required.");

            if (string.IsNullOrWhiteSpace(dto.GooglePlaceId))
                return BadRequest("GooglePlaceId is required.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var alreadyExists = await _dbContext.TripDestinations
                .AnyAsync(d => d.TripId == id && d.GooglePlaceId == dto.GooglePlaceId);

            if (alreadyExists)
                return Conflict("This destination is already added to the trip.");

            var destination = new TripDestination
            {
                Id = Guid.NewGuid(),
                TripId = id,
                GooglePlaceId = dto.GooglePlaceId,
                Name = dto.Name,
                Latitude = dto.Latitude,
                Longitude = dto.Longitude,
                Order = dto.Order,
                StartDate = ToUtc(dto.StartDate),
                EndDate = ToUtc(dto.EndDate),
                CreatedAt = DateTime.UtcNow
            };

            await _coordinates.FillAsync(new[] { destination }, 1, HttpContext.RequestAborted);
            _dbContext.TripDestinations.Add(destination);
            await _dbContext.SaveChangesAsync();

            // Keep the trip's dates in step with its stops.
            var trip = await _dbContext.Trips.Include(t => t.Destinations).FirstOrDefaultAsync(t => t.Id == id);
            if (trip != null)
            {
                var datesChanged = RecalculateTripDates(trip, keepWhenUndated: true);
                var orderChanged = OrderStopsByDate(trip);
                if (datesChanged || orderChanged)
                    await _dbContext.SaveChangesAsync();
            }

            return Ok(new { destination.Id, destination.GooglePlaceId, destination.Name, destination.Latitude, destination.Longitude });
        }

        [HttpDelete("{id}/destinations/{destinationId}")]
        public async Task<IActionResult> DeleteDestination(Guid id, Guid destinationId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var trip = await _dbContext.Trips
                .Include(t => t.Destinations)
                .FirstOrDefaultAsync(t => t.Id == id);
            var destination = trip?.Destinations.FirstOrDefault(d => d.Id == destinationId);

            if (destination == null)
                return NotFound("Destination not found.");
            if (destination.Id == EffectivePrimaryId(trip))
                return BadRequest("This is the trip's primary destination. Make another stop primary first.");

            // The stop's itinerary entries go with it (the FK is NO ACTION, so
            // leaving them would block the delete).
            var itineraryItems = await _dbContext.ItineraryItems
                .Where(i => i.DestinationId == destination.Id)
                .ToListAsync();
            _dbContext.ItineraryItems.RemoveRange(itineraryItems);

            _dbContext.TripDestinations.Remove(destination);
            trip.Destinations.Remove(destination);
            // Without this the trip kept the removed stop's dates (e.g. still
            // starting on the 6th after that stop was gone).
            RecalculateTripDates(trip, keepWhenUndated: true);
            await _dbContext.SaveChangesAsync();

            return Ok(new { message = "Destination removed from trip.", trip.StartDate, trip.EndDate });
        }

        [HttpPut("{id}/destinations/dates")]
        public async Task<IActionResult> UpdateDestinationDates(Guid id, [FromBody] List<UpdateDestinationDateDto> dtos)
        {
            if (dtos == null || dtos.Count == 0)
                return BadRequest("At least one destination date update is required.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var trip = await _dbContext.Trips
                .Include(t => t.Destinations)
                .FirstOrDefaultAsync(t => t.Id == id);

            if (trip == null)
                return NotFound("Trip not found.");

            // Validate all destination IDs belong to this trip
            var tripDestinationIds = trip.Destinations.Select(d => d.Id).ToHashSet();
            foreach (var dto in dtos)
            {
                if (!tripDestinationIds.Contains(dto.DestinationId))
                    return BadRequest($"Destination {dto.DestinationId} does not belong to this trip.");
            }

            // Update each destination's dates
            foreach (var dto in dtos)
            {
                var destination = trip.Destinations.First(d => d.Id == dto.DestinationId);
                destination.StartDate = ToUtc(dto.StartDate);
                destination.EndDate = ToUtc(dto.EndDate);
            }

            // Recalculate trip dates from all destinations, and keep the stops
            // in date order (the primary destination stays the same).
            RecalculateTripDates(trip, keepWhenUndated: false);
            OrderStopsByDate(trip);
            trip.UpdatedAt = DateTime.UtcNow;

            await _dbContext.SaveChangesAsync();

            return Ok(new
            {
                trip.Id,
                trip.Name,
                trip.StartDate,
                trip.EndDate,
                trip.Status,
                Destinations = trip.Destinations.Select(d => new
                {
                    d.Id,
                    d.Name,
                    d.StartDate,
                    d.EndDate
                })
            });
        }

        /// <summary>
        /// Put a trip's stops in a new order: the body lists every stop id, first
        /// to last. The primary destination does not change.
        /// </summary>
        [HttpPut("{id}/destinations/order")]
        public async Task<IActionResult> ReorderDestinations(Guid id, [FromBody] List<Guid> destinationIds)
        {
            if (destinationIds == null || destinationIds.Count == 0)
                return BadRequest("Give the stops in their new order.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var trip = await _dbContext.Trips
                .Include(t => t.Destinations)
                .FirstOrDefaultAsync(t => t.Id == id);
            if (trip == null)
                return NotFound("Trip not found.");

            var current = trip.Destinations.Select(d => d.Id).ToHashSet();
            if (destinationIds.Count != current.Count || !destinationIds.All(current.Contains) || destinationIds.Distinct().Count() != current.Count)
                return BadRequest("The new order must list each of the trip's stops exactly once.");

            trip.PrimaryDestinationId ??= EffectivePrimaryId(trip); // pin it before the order changes
            for (var i = 0; i < destinationIds.Count; i++)
                trip.Destinations.First(d => d.Id == destinationIds[i]).Order = i;
            trip.UpdatedAt = DateTime.UtcNow;

            await _dbContext.SaveChangesAsync();
            return Ok(new
            {
                trip.Id,
                trip.PrimaryDestination,
                Destinations = trip.Destinations.OrderBy(d => d.Order).Select(d => new { d.Id, d.Name, d.Order, d.StartDate, d.EndDate })
            });
        }

        /// <summary>
        /// Make a stop the trip's primary destination: its name on cards, its
        /// cover photo. The route order does not change.
        /// </summary>
        [HttpPut("{id}/primary-destination")]
        public async Task<IActionResult> SetPrimaryDestination(Guid id, [FromBody] SetPrimaryDestinationDto dto)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var trip = await _dbContext.Trips
                .Include(t => t.Destinations)
                .FirstOrDefaultAsync(t => t.Id == id);
            var stop = trip?.Destinations.FirstOrDefault(d => d.Id == dto?.DestinationId);
            if (stop == null)
                return NotFound("Destination not found.");

            trip.PrimaryDestinationId = stop.Id;
            trip.PrimaryDestination = stop.Name;
            trip.CoverPhotoUrl = null; // the cover is now this stop's photo
            trip.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();

            return Ok(new { trip.Id, PrimaryDestinationId = stop.Id, trip.PrimaryDestination });
        }

        /// <summary>The primary stop's id: the chosen one, else the first stop.</summary>
        private static Guid? EffectivePrimaryId(Trip trip) =>
            trip.PrimaryDestinationId
            ?? trip.Destinations.OrderBy(d => d.Order).ThenBy(d => d.CreatedAt).Select(d => (Guid?)d.Id).FirstOrDefault();

        /// <summary>
        /// Keep stops in date order: dated stops by start date, undated ones
        /// after them in their current order. Pins the primary destination first
        /// (older trips take it from the order), so reordering never changes it.
        /// Returns true when the order changed.
        /// </summary>
        private static bool OrderStopsByDate(Trip trip)
        {
            if (trip.Destinations.Count < 2)
                return false;
            trip.PrimaryDestinationId ??= EffectivePrimaryId(trip);

            var sorted = trip.Destinations
                .OrderBy(d => d.StartDate.HasValue ? 0 : 1)
                .ThenBy(d => d.StartDate)
                .ThenBy(d => d.Order)
                .ThenBy(d => d.CreatedAt)
                .ToList();
            var changed = false;
            for (var i = 0; i < sorted.Count; i++)
            {
                if (sorted[i].Order != i)
                {
                    sorted[i].Order = i;
                    changed = true;
                }
            }
            return changed;
        }

        /// <summary>
        /// A trip's dates follow its stops: earliest stop start to latest stop
        /// end. With no dated stop, keepWhenUndated leaves the trip's own dates
        /// alone (trips created with dates on the trip only); otherwise they are
        /// cleared. Returns true when the dates changed.
        /// </summary>
        private static bool RecalculateTripDates(Trip trip, bool keepWhenUndated)
        {
            var starts = trip.Destinations.Where(d => d.StartDate.HasValue).Select(d => d.StartDate!.Value).ToList();
            var ends = trip.Destinations.Where(d => d.EndDate.HasValue).Select(d => d.EndDate!.Value).ToList();
            if (starts.Count == 0 && ends.Count == 0 && keepWhenUndated)
                return false;

            DateTime? newStart = starts.Count > 0 ? starts.Min() : null;
            DateTime? newEnd = ends.Count > 0 ? ends.Max() : null;
            if (newStart == trip.StartDate && newEnd == trip.EndDate)
                return false;

            trip.StartDate = newStart;
            trip.EndDate = newEnd;
            trip.UpdatedAt = DateTime.UtcNow;
            return true;
        }

        [HttpPut("{id}/budget")]
        public async Task<IActionResult> SetBudget(Guid id, [FromBody] SetTripBudgetDto dto)
        {
            if (dto.TotalBudget <= 0)
                return BadRequest("Budget must be greater than zero.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            // Owners and editors; viewers can only look.
            if (role != "owner" && role != "member")
                return Forbid();

            var trip = await _dbContext.Trips.FirstOrDefaultAsync(t => t.Id == id);

            if (trip == null)
                return NotFound("Trip not found.");

            trip.TotalBudget = dto.TotalBudget;
            trip.Currency = string.IsNullOrWhiteSpace(dto.Currency) ? "₹" : dto.Currency;
            trip.UpdatedAt = DateTime.UtcNow;

            await _dbContext.SaveChangesAsync();

            return Ok(new { trip.TotalBudget, trip.Currency });
        }

        /// <summary>
        /// An agency trip's package details (price, inclusions, pickup,
        /// contacts, terms), saved whole; empty clears them. Owners and editors.
        /// </summary>
        [HttpPut("{id}/package")]
        public async Task<IActionResult> SetPackage(Guid id, [FromBody] TripPackage? dto)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            var trip = await _dbContext.Trips.FirstOrDefaultAsync(t => t.Id == id);
            if (trip == null)
                return NotFound("Trip not found.");
            if (!trip.IsAgencyTrip)
                return BadRequest("Package details are for agency trips.");

            trip.PackageJson = TripPackage.Serialize(dto);
            trip.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();

            return Ok(new { Package = TripPackage.Parse(trip.PackageJson) });
        }

        /// <summary>
        /// Copies a trip into a new trip owned by the caller (anyone on the trip
        /// can do this): its stops, saved places, checklist (all unticked) and,
        /// when a new start date is given, the itinerary moved to the new dates.
        /// Without a start date the copy has no dates, so its itinerary is left
        /// out. Expenses, members, polls and announcements stay with the original.
        /// </summary>
        [HttpPost("{id}/duplicate")]
        public async Task<IActionResult> Duplicate(Guid id, [FromBody] DuplicateTripDto? dto)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");

            var source = await _dbContext.Trips
                .Include(t => t.Destinations)
                    .ThenInclude(d => d.Places)
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == id);
            if (source == null)
                return NotFound("Trip not found.");

            var name = string.IsNullOrWhiteSpace(dto?.Name) ? $"{source.Name} (copy)" : dto!.Name!.Trim();
            // An agency reusing a plan for the next group: an agency trip again, with its own link
            // (unless the app says personal: a copy made in personal mode).
            var asAgency = dto?.IsAgencyTrip != false && await _dbContext.AgencyProfiles.AnyAsync(a => a.UserId == userId.Value);
            var trip = await CopyAsync(source, userId.Value, name, ToUtc(dto?.StartDate)?.Date, asAgency);

            return Ok(new { trip.Id, trip.Name, trip.StartDate, trip.EndDate, trip.Status });
        }

        /// <summary>
        /// "Use this plan" on a trip idea (Explore's Trip ideas, opened by its
        /// public link): a copy of it in your trips, starting on the day you
        /// pick, every day planned. { name, startDate }. Only trip ideas: other
        /// public links are for looking at. Returns the new trip.
        /// </summary>
        [HttpPost("/api/public/trips/{shareId}/use")]
        public async Task<IActionResult> UseTripIdea(Guid shareId, [FromBody] DuplicateTripDto? dto)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var source = await _dbContext.Trips
                .Include(t => t.Destinations)
                    .ThenInclude(d => d.Places)
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.PublicShareId == shareId);
            if (source == null)
                return NotFound("This trip link was turned off or replaced.");
            if (!source.IsReadyMade)
                return BadRequest("Only trip ideas can be copied from their link.");
            if (dto?.StartDate == null)
                return BadRequest("Pick a start date.");

            var name = string.IsNullOrWhiteSpace(dto.Name) ? source.Name : dto.Name!.Trim();
            var trip = await CopyAsync(source, userId.Value, name, ToUtc(dto.StartDate)?.Date, asAgency: false);
            // The cover photo is the idea's own picture (Google's would be the stop's anyway).
            if (TripIdea.Parse(source.IdeaJson)?.Photos.FirstOrDefault()?.Url is string cover)
            {
                trip.CoverPhotoUrl = cover;
                await _dbContext.SaveChangesAsync();
            }
            await _dbContext.Trips.Where(t => t.Id == source.Id)
                .ExecuteUpdateAsync(t => t.SetProperty(x => x.ReadyMadeCopies, x => x.ReadyMadeCopies + 1));

            return Ok(new { trip.Id, trip.Name, trip.StartDate, trip.EndDate, trip.Status });
        }

        /// <summary>
        /// A copy of source owned by userId: its stops, saved places, checklist
        /// (all unticked) and, given a start date, the itinerary moved to the
        /// new dates (without one, no dates and no itinerary). Saved.
        /// </summary>
        private async Task<Trip> CopyAsync(Trip source, Guid userId, string name, DateTime? newStart, bool asAgency)
        {
            if (name.Length > 200) name = name[..200];
            // How far every date moves: from the old start to the new one.
            TimeSpan? shift = newStart != null && source.StartDate != null
                ? newStart.Value - source.StartDate.Value.Date
                : null;
            DateTime? Move(DateTime? d) => d == null || shift == null ? null : DateTime.SpecifyKind(d.Value + shift.Value, DateTimeKind.Utc);

            var trip = new Trip
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Name = name,
                Description = source.Description,
                StartDate = shift != null ? Move(source.StartDate) : null,
                EndDate = shift != null ? Move(source.EndDate) : null,
                CoverPhotoUrl = PlacePhotoLinks.ForStoring(source.CoverPhotoUrl),
                TravelersCount = source.TravelersCount,
                PrimaryDestination = source.PrimaryDestination,
                TotalBudget = source.TotalBudget,
                Currency = source.Currency,
                // The next group gets the same package (price, inclusions, contacts).
                PackageJson = source.PackageJson,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            if (asAgency)
            {
                trip.IsAgencyTrip = true;
                trip.PublicShareId = Guid.NewGuid();
            }
            _dbContext.Trips.Add(trip);
            _dbContext.TripMembers.Add(new TripMember
            {
                Id = Guid.NewGuid(),
                TripId = trip.Id,
                UserId = userId,
                Role = "owner",
                JoinedAt = DateTime.UtcNow
            });

            // Stops and their saved places, keeping old → new ids for the itinerary.
            var stopIds = new Dictionary<Guid, Guid>();
            var placeIds = new Dictionary<Guid, Guid>();
            foreach (var d in source.Destinations)
            {
                var stop = new TripDestination
                {
                    Id = Guid.NewGuid(),
                    TripId = trip.Id,
                    GooglePlaceId = d.GooglePlaceId,
                    Name = d.Name,
                    Latitude = d.Latitude,
                    Longitude = d.Longitude,
                    CoordinatesAt = d.CoordinatesAt,
                    Order = d.Order,
                    StartDate = Move(d.StartDate),
                    EndDate = Move(d.EndDate),
                    CreatedAt = d.CreatedAt
                };
                stopIds[d.Id] = stop.Id;
                _dbContext.TripDestinations.Add(stop);
                foreach (var p in d.Places)
                {
                    var place = new TripPlace
                    {
                        Id = Guid.NewGuid(),
                        TripDestinationId = stop.Id,
                        PlaceId = p.PlaceId,
                        PlaceName = p.PlaceName,
                        Category = p.Category,
                        Latitude = p.Latitude,
                        Longitude = p.Longitude,
                        CoordinatesAt = p.CoordinatesAt,
                        Notes = p.Notes,
                        IsCustom = p.IsCustom,
                        // A stay keeps its nights, moved with the trip (no booking details: those were someone's own).
                        CheckIn = Move(p.CheckIn),
                        CheckOut = Move(p.CheckOut),
                        CheckInTime = p.CheckInTime,
                        CheckOutTime = p.CheckOutTime,
                        CreatedAt = p.CreatedAt
                    };
                    placeIds[p.Id] = place.Id;
                    _dbContext.TripPlaces.Add(place);
                }
            }
            if (source.PrimaryDestinationId != null && stopIds.TryGetValue(source.PrimaryDestinationId.Value, out var primary))
                trip.PrimaryDestinationId = primary;

            if (shift != null)
            {
                var items = await _dbContext.ItineraryItems.AsNoTracking()
                    .Where(i => i.TripId == source.Id).ToListAsync();
                foreach (var i in items)
                {
                    if (!stopIds.TryGetValue(i.DestinationId, out var stopId)) continue;
                    _dbContext.ItineraryItems.Add(new ItineraryItem
                    {
                        Id = Guid.NewGuid(),
                        TripId = trip.Id,
                        DestinationId = stopId,
                        TripPlaceId = i.TripPlaceId != null && placeIds.TryGetValue(i.TripPlaceId.Value, out var pid) ? pid : null,
                        Title = i.Title,
                        Category = i.Category,
                        ScheduledDate = DateTime.SpecifyKind(i.ScheduledDate + shift.Value, DateTimeKind.Utc),
                        StartTime = i.StartTime,
                        EndTime = i.EndTime,
                        Notes = i.Notes,
                        Slot = i.Slot,
                        SortOrder = i.SortOrder,
                        // Check-in / check-out stay tied to the copied stay's nights.
                        StayRole = i.TripPlaceId != null && placeIds.ContainsKey(i.TripPlaceId.Value) ? i.StayRole : null,
                        CreatedAt = DateTime.UtcNow
                    });
                }
            }

            var checklist = await _dbContext.TripChecklistItems.AsNoTracking()
                .Where(c => c.TripId == source.Id).ToListAsync();
            foreach (var c in checklist)
            {
                _dbContext.TripChecklistItems.Add(new TripChecklistItem
                {
                    Id = Guid.NewGuid(),
                    TripId = trip.Id,
                    Title = c.Title,
                    Category = c.Category,
                    DueDate = Move(c.DueDate),
                    IsCompleted = false,
                    CreatedByUserId = userId,
                    CreatedAt = DateTime.UtcNow,
                    Order = c.Order
                });
            }

            await _dbContext.SaveChangesAsync();
            return trip;
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(id, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner")
                return Forbid();

            var trip = await _dbContext.Trips.FirstOrDefaultAsync(t => t.Id == id);

            if (trip == null)
                return NotFound("Trip not found.");

            _dbContext.Trips.Remove(trip);
            await _dbContext.SaveChangesAsync();

            return Ok(new { message = "Trip deleted." });
        }



        private async Task<Guid?> GetCurrentUserId()
        {
            var firebaseUid = User.FindFirst("firebase_uid")?.Value;
            if (string.IsNullOrEmpty(firebaseUid))
                return null;

            var user = await _dbContext.Users.FirstOrDefaultAsync(u => u.FirebaseId == firebaseUid);
            return user?.Id;
        }

        private async Task<string?> GetMemberRole(Guid tripId, Guid userId)
        {
            var member = await _dbContext.TripMembers
                .FirstOrDefaultAsync(m => m.TripId == tripId && m.UserId == userId);
            return member?.Role;
        }

        private static DateTime? ToUtc(DateTime? dt) =>
            dt.HasValue ? DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc) : null;
    }

    public class SetPrimaryDestinationDto
    {
        public Guid DestinationId { get; set; }
    }

    public class DuplicateTripDto
    {
        public string? Name { get; set; }
        /// <summary>New start date; every date in the copy moves with it. Null = no dates.</summary>
        public DateTime? StartDate { get; set; }
        /// <summary>Agency accounts: false = a personal copy (personal mode). Null = as before.</summary>
        public bool? IsAgencyTrip { get; set; }
    }
}
