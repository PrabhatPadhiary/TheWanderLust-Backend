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
    [Route("api/trips/{tripId}/destinations/{destinationId}/places")]
    [Authorize]
    public class TripPlacesController : ControllerBase
    {
        private readonly AppDbContext _dbContext;

        public TripPlacesController(AppDbContext dbContext)
        {
            _dbContext = dbContext;
        }

        [HttpGet]
        public async Task<IActionResult> GetAll(Guid tripId, Guid destinationId)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");

            // All roles (owner, member, viewer) can view places
            if (!await DestinationExistsAsync(tripId, destinationId))
                return NotFound("Destination not found.");

            var places = await _dbContext.TripPlaces
                .Where(p => p.TripDestinationId == destinationId)
                .OrderBy(p => p.Category)
                .Select(p => new
                {
                    p.Id,
                    p.PlaceId,
                    p.PlaceName,
                    // A stay made by hand is an address: no photo.
                    PhotoUrl = p.IsCustom ? null : PlacePhotoLinks.ForPlace(Request, p.PlaceId),
                    p.Category,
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
                .ToListAsync();

            return Ok(places);
        }

        [HttpPost]
        public async Task<IActionResult> Add(Guid tripId, Guid destinationId, [FromBody] CreateTripPlaceDto dto)
        {
            if (dto == null)
                return BadRequest("A place is required.");
            // A stay made by hand (an Airbnb) needs a name; its address is optional.
            if (dto.IsCustom)
            {
                dto.Category = "stay";
                dto.PlaceId = dto.PlaceId?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(dto.PlaceName))
                    return BadRequest("Give the stay a name.");
            }
            else if (string.IsNullOrWhiteSpace(dto.PlaceId))
                return BadRequest("PlaceId is required.");

            if (string.IsNullOrWhiteSpace(dto.Category))
                return BadRequest("Category is required (food | stay | activity).");
            var stayError = StayError(dto.CheckIn, dto.CheckOut, dto.BookingUrl);
            if (stayError != null)
                return BadRequest(stayError);

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Trip not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            if (!await DestinationExistsAsync(tripId, destinationId))
                return NotFound("Destination not found.");

            var alreadyAdded = !dto.IsCustom && await _dbContext.TripPlaces
                .AnyAsync(p => p.TripDestinationId == destinationId && p.PlaceId == dto.PlaceId);

            if (alreadyAdded)
                return Conflict("Place already added to this destination.");

            var place = new TripPlace
            {
                Id = Guid.NewGuid(),
                TripDestinationId = destinationId,
                PlaceId = dto.PlaceId,
                PlaceName = Clip(dto.PlaceName, 200)!,
                Category = dto.Category,
                Latitude = dto.Latitude,
                Longitude = dto.Longitude,
                Notes = dto.Notes,
                CreatedAt = DateTime.UtcNow,
                IsCustom = dto.IsCustom,
            };
            ApplyStay(place, dto.CheckIn, dto.CheckOut, dto.CheckInTime, dto.CheckOutTime,
                dto.BookingUrl, dto.ConfirmationCode);

            _dbContext.TripPlaces.Add(place);
            await StayItinerary.SyncAsync(_dbContext, place, tripId);
            await _dbContext.SaveChangesAsync();

            return Ok(StayResult(place));
        }

        public class SetTripPlaceCategoryDto
        {
            public string? Category { get; set; }
        }

        /// <summary>
        /// Move a saved place to another list (stay | food | activity), e.g. a
        /// friend's flat that was guessed as an activity. Owners and editors.
        /// </summary>
        [HttpPatch("/api/trip-places/{id}/category")]
        public async Task<IActionResult> SetCategory(Guid id, [FromBody] SetTripPlaceCategoryDto dto)
        {
            var category = dto?.Category?.Trim().ToLowerInvariant();
            if (category is not ("stay" or "food" or "activity"))
                return BadRequest("Category must be stay, food or activity.");

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var place = await _dbContext.TripPlaces
                .Include(p => p.TripDestination)
                .FirstOrDefaultAsync(p => p.Id == id);
            if (place == null)
                return NotFound("Place not found.");

            var role = await GetMemberRole(place.TripDestination.TripId, userId.Value);
            if (role == null)
                return NotFound("Place not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            place.Category = category;
            await _dbContext.SaveChangesAsync();

            return Ok(new { place.Id, place.PlaceId, place.PlaceName, place.Category });
        }

        /// <summary>
        /// A stay's nights, check-in/out times and booking (all at once; what's
        /// left out is cleared). Its "Check in" / "Check out" itinerary entries
        /// follow. Name and address change only on stays made by hand.
        /// Owners and editors.
        /// </summary>
        [HttpPut("/api/trip-places/{id}/stay")]
        public async Task<IActionResult> UpdateStay(Guid id, [FromBody] UpdateStayDto dto)
        {
            if (dto == null)
                return BadRequest("Nothing to save.");
            var stayError = StayError(dto.CheckIn, dto.CheckOut, dto.BookingUrl);
            if (stayError != null)
                return BadRequest(stayError);

            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var place = await _dbContext.TripPlaces
                .Include(p => p.TripDestination)
                .FirstOrDefaultAsync(p => p.Id == id);
            if (place == null)
                return NotFound("Place not found.");

            var tripId = place.TripDestination.TripId;
            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Place not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            if (place.IsCustom)
            {
                if (string.IsNullOrWhiteSpace(dto.PlaceName))
                    return BadRequest("Give the stay a name.");
                place.PlaceName = Clip(dto.PlaceName, 200)!;
                var newPlaceId = dto.PlaceId?.Trim() ?? "";
                if (newPlaceId != place.PlaceId)
                {
                    // New address: its coordinates are looked up again.
                    place.PlaceId = newPlaceId;
                    place.Latitude = null;
                    place.Longitude = null;
                    place.CoordinatesAt = null;
                }
            }
            place.Category = "stay";
            place.Notes = Clip(dto.Notes, 1000);
            ApplyStay(place, dto.CheckIn, dto.CheckOut, dto.CheckInTime, dto.CheckOutTime,
                dto.BookingUrl, dto.ConfirmationCode);

            await StayItinerary.SyncAsync(_dbContext, place, tripId);
            await _dbContext.SaveChangesAsync();

            return Ok(StayResult(place));
        }

        private static string? Clip(string? value, int max)
        {
            var v = value?.Trim();
            if (string.IsNullOrEmpty(v)) return null;
            return v.Length > max ? v[..max] : v;
        }

        private static string? StayError(DateTime? checkIn, DateTime? checkOut, string? bookingUrl)
        {
            if ((checkIn == null) != (checkOut == null))
                return "Pick both the check-in and check-out days.";
            if (checkIn != null && checkOut!.Value.Date <= checkIn.Value.Date)
                return "Check-out has to be after check-in.";
            if (checkIn != null && (checkOut!.Value.Date - checkIn.Value.Date).TotalDays > 90)
                return "A stay can be at most 90 nights.";
            var url = bookingUrl?.Trim();
            if (!string.IsNullOrEmpty(url)
                && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http")))
                return "The booking link should start with https://";
            return null;
        }

        private static void ApplyStay(TripPlace place, DateTime? checkIn, DateTime? checkOut,
            string? checkInTime, string? checkOutTime, string? bookingUrl, string? confirmationCode)
        {
            place.CheckIn = StayItinerary.Day(checkIn);
            place.CheckOut = StayItinerary.Day(checkOut);
            place.CheckInTime = StayItinerary.CleanTime(checkInTime);
            place.CheckOutTime = StayItinerary.CleanTime(checkOutTime);
            place.BookingUrl = Clip(bookingUrl, 1000);
            place.ConfirmationCode = Clip(confirmationCode, 100);
        }

        private object StayResult(TripPlace place) => new
        {
            place.Id,
            // The stop it's on (a notification to the others opens it there).
            DestinationId = place.TripDestinationId,
            place.PlaceId,
            place.PlaceName,
            place.Category,
            place.Notes,
            place.IsCustom,
            place.CheckIn,
            place.CheckOut,
            place.CheckInTime,
            place.CheckOutTime,
            place.BookingUrl,
            place.ConfirmationCode,
            PhotoUrl = place.IsCustom ? null : PlacePhotoLinks.ForPlace(Request, place.PlaceId),
        };

        [HttpDelete("/api/trip-places/{id}")]
        public async Task<IActionResult> Remove(Guid id)
        {
            var userId = await GetCurrentUserId();
            if (userId == null)
                return Unauthorized();

            var place = await _dbContext.TripPlaces
                .Include(p => p.TripDestination)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (place == null)
                return NotFound("Place not found.");

            var tripId = place.TripDestination.TripId;

            var role = await GetMemberRole(tripId, userId.Value);
            if (role == null)
                return NotFound("Place not found.");
            if (role != "owner" && role != "member")
                return Forbid();

            // The place's itinerary entries go with it (otherwise the FK's
            // SET NULL would leave them behind as unlinked items).
            var itineraryItems = await _dbContext.ItineraryItems
                .Where(i => i.TripPlaceId == place.Id)
                .ToListAsync();
            _dbContext.ItineraryItems.RemoveRange(itineraryItems);

            _dbContext.TripPlaces.Remove(place);

            // Added and removed again before the "added N places" push went
            // out (a tick and untick while browsing): drop its queued
            // notification, so nobody hears about a place that isn't there.
            var queued = await _dbContext.PendingNotifications
                .Where(n => n.TripId == tripId
                    && n.Kind == NotificationKinds.Places
                    && n.ItemName == place.PlaceName)
                .OrderByDescending(n => n.CreatedAt)
                .FirstOrDefaultAsync();
            if (queued != null)
                _dbContext.PendingNotifications.Remove(queued);

            await _dbContext.SaveChangesAsync();

            return Ok(new { message = "Place removed from trip.", removedItineraryItems = itineraryItems.Count });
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

        private async Task<bool> DestinationExistsAsync(Guid tripId, Guid destinationId)
        {
            return await _dbContext.TripDestinations
                .AnyAsync(d => d.Id == destinationId && d.TripId == tripId);
        }
    }
}
