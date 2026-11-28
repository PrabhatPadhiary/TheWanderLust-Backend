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
                    p.Vicinity,
                    p.Rating,
                    p.UserRatingsTotal,
                    p.PhotoUrl,
                    p.Category,
                    p.Notes,
                    p.CreatedAt
                })
                .ToListAsync();

            return Ok(places);
        }

        [HttpPost]
        public async Task<IActionResult> Add(Guid tripId, Guid destinationId, [FromBody] CreateTripPlaceDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto?.PlaceId))
                return BadRequest("PlaceId is required.");

            if (string.IsNullOrWhiteSpace(dto.Category))
                return BadRequest("Category is required (food | stay | activity).");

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

            var alreadyAdded = await _dbContext.TripPlaces
                .AnyAsync(p => p.TripDestinationId == destinationId && p.PlaceId == dto.PlaceId);

            if (alreadyAdded)
                return Conflict("Place already added to this destination.");

            var place = new TripPlace
            {
                Id = Guid.NewGuid(),
                TripDestinationId = destinationId,
                PlaceId = dto.PlaceId,
                PlaceName = dto.PlaceName,
                Vicinity = dto.Vicinity,
                Rating = dto.Rating,
                UserRatingsTotal = dto.UserRatingsTotal,
                PhotoUrl = PlacePhotoLinks.StripKey(dto.PhotoUrl),
                Category = dto.Category,
                Latitude = dto.Latitude,
                Longitude = dto.Longitude,
                Notes = dto.Notes,
                CreatedAt = DateTime.UtcNow
            };

            _dbContext.TripPlaces.Add(place);
            await _dbContext.SaveChangesAsync();

            return Ok(new { place.Id, place.PlaceId, place.PlaceName, place.Category });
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
