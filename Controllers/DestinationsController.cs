using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using TheWanderLustWebAPI.Services;
using TheWanderLustWebAPI.Settings;

namespace TheWanderLustWebAPI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    // Every endpoint here can call Google Places (paid): rate-limited per IP.
    // Photo endpoints use a looser limit (see their attributes).
    [EnableRateLimiting(RateLimits.Google)]
    public class DestinationsController : ControllerBase
    {
        private readonly IGooglePlacesService _placesService;
        private readonly PlacePhotoService _placePhotos;
        private readonly GooglePlacesClient _places;
        private readonly bool _samplePhotos;

        public DestinationsController(
            IGooglePlacesService placesService,
            PlacePhotoService placePhotos,
            GooglePlacesClient places,
            IOptions<GooglePlacesSettings> placesSettings,
            IWebHostEnvironment environment)
        {
            _placesService = placesService;
            _placePhotos = placePhotos;
            _places = places;
            _samplePhotos = environment.IsDevelopment() && placesSettings.Value.UseSamplePhotos;
        }

        /// <summary>
        /// Place autocomplete. By default only regions (cities, areas, countries);
        /// scope=all also returns specific places such as restaurants, hotels and
        /// landmarks (used when tagging places in a journal). Each result carries
        /// Google's place types so clients can tell a city from a business.
        /// lat + lng (+ radius in metres, default 50 km) keep results inside that
        /// circle, e.g. only places in the journal's destination city.
        /// </summary>
        [HttpGet("search")]
        public async Task<IActionResult> Search(
            [FromQuery] string query,
            [FromQuery] string? scope,
            [FromQuery] double? lat,
            [FromQuery] double? lng,
            [FromQuery] int? radius,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(query) || query.Length < 2)
                return BadRequest("Query must be at least 2 characters.");

            var allPlaces = string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);
            var near = lat.HasValue && lng.HasValue
                && lat.Value is >= -90 and <= 90 && lng.Value is >= -180 and <= 180;
            var radiusMetres = Math.Clamp(radius ?? 50000, 1000, 500000);

            try
            {
                var within = near ? new MapCircle(lat!.Value, lng!.Value, radiusMetres) : null;
                var predictions = await _places.AutocompleteAsync(query, !allPlaces, within, cancellationToken);

                var results = predictions.Select(p => new
                {
                    placeId = p.PlaceId,
                    name = p.StructuredFormat?.MainText?.Text ?? p.Text?.Text,
                    description = p.Text?.Text,
                    secondary = p.StructuredFormat?.SecondaryText?.Text ?? "",
                    types = p.Types ?? new List<string>()
                }).ToList();

                return Ok(results);
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve autocomplete results from Google Places API.");
            }
        }

        // Home's "Near you" row asks for no limit. Each place shown loads a photo,
        // and every photo is a paid Google request, so keep this small.
        private const int DefaultNearbyLimit = 5;
        private const int MaxNearbyLimit = 10; // older apps ask for 20 and show them all at once

        // What the "Near you" list shows (Places API New field mask).
        private const string NearbyFields = "id,displayName,shortFormattedAddress,rating,userRatingCount,currentOpeningHours,location,photos,types";

        // Google place types the "Near you" list can ask for.
        private static readonly HashSet<string> NearbyTypes = new(StringComparer.Ordinal)
        {
            "tourist_attraction", "restaurant", "cafe", "park", "museum", "bar", "shopping_mall",
        };

        // Google also marks some hotels, restaurants and shops as a "tourist
        // attraction". Hotels never belong in the sights; food, shops and travel
        // agents only when the place is a real sight too (a museum with a café).
        private static readonly HashSet<string> NotSights = new(StringComparer.Ordinal)
        {
            "restaurant", "cafe", "bar", "bakery", "food", "meal_takeaway", "meal_delivery", "night_club",
            "store", "shopping_mall", "clothing_store", "jewelry_store", "supermarket", "convenience_store",
            "travel_agency", "real_estate_agency",
        };
        private static readonly HashSet<string> RealSights = new(StringComparer.Ordinal)
        {
            "museum", "art_gallery", "park", "natural_feature", "zoo", "aquarium", "amusement_park",
            "place_of_worship", "hindu_temple", "church", "mosque", "synagogue", "stadium",
        };

        private static bool IsSight(NewPlace place)
        {
            var types = place.Types;
            if (types == null) return true;
            if (types.Contains("lodging")) return false;
            return types.Any(RealSights.Contains) || !types.Any(NotSights.Contains);
        }

        /// <summary>
        /// Get places near a latitude and longitude: tourist attractions by
        /// default, or one of a few other Google place types (food, cafés, ...).
        /// <paramref name="limit"/> caps the count (at most MaxNearbyLimit). Places
        /// with a photo come first, so cards rarely need a placeholder.
        /// <paramref name="all"/>: everything Google found in the one search (up to
        /// 20), for the app's "Show more places", which shows them in two steps.
        /// </summary>
        [HttpGet("nearby")]
        public async Task<IActionResult> Nearby(
            [FromQuery] double lat,
            [FromQuery] double lng,
            [FromQuery] int radius = 30000,
            [FromQuery] string type = "tourist_attraction",
            [FromQuery] int limit = DefaultNearbyLimit,
            [FromQuery] bool all = false,
            CancellationToken cancellationToken = default)
        {
            if (lat == 0 && lng == 0)
                return BadRequest("Valid latitude and longitude are required.");
            if (!NearbyTypes.Contains(type))
                return BadRequest("Unsupported place type.");
            radius = Math.Clamp(radius, 500, 50000);
            limit = Math.Clamp(limit, 1, MaxNearbyLimit);

            try
            {
                var places = await _places.SearchNearbyAsync(
                    type, new MapCircle(lat, lng, radius), NearbyFields, cancellationToken);

                static bool HasPhoto(NewPlace p) => p.Photos?.Any(ph => GooglePlacesClient.IsPhotoName(ph.Name)) == true;

                var results = places
                    .Where(p => !string.IsNullOrEmpty(p.Id))
                    .Where(p => type != "tourist_attraction" || IsSight(p))
                    .OrderByDescending(HasPhoto)
                    .Select(p => new
                    {
                        placeId = p.Id,
                        name = p.Name,
                        vicinity = p.ShortFormattedAddress ?? p.FormattedAddress ?? "",
                        rating = p.Rating ?? 0,
                        userRatingsTotal = p.UserRatingCount ?? 0,
                        openNow = p.CurrentOpeningHours?.OpenNow,
                        photoReference = p.Photos?.FirstOrDefault(ph => GooglePlacesClient.IsPhotoName(ph.Name))?.Name ?? "",
                        lat = p.Location?.Latitude ?? 0,
                        lng = p.Location?.Longitude ?? 0
                    })
                    .ToList();

                return Ok(all ? results : results.Take(limit));
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve nearby places from Google Places API.");
            }
        }

        // Kinds of place the website's "add a place" search can ask for.
        private static readonly HashSet<string> FindTypes = new(StringComparer.Ordinal)
        {
            "tourist_attraction", "restaurant", "lodging",
        };

        /// <summary>
        /// A few places matching free text (the website's "add a place to a
        /// trip" and "tag a place in a story"), best match first. lat + lng
        /// favour places near there; type keeps one kind (tourist_attraction,
        /// restaurant, lodging). Each has a photo link (our proxy) when Google
        /// has a photo.
        /// </summary>
        [HttpGet("find")]
        public async Task<IActionResult> Find(
            [FromQuery] string query,
            [FromQuery] double? lat,
            [FromQuery] double? lng,
            [FromQuery] string? type,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
                return BadRequest("Query must be at least 2 characters.");
            if (!string.IsNullOrEmpty(type) && !FindTypes.Contains(type))
                return BadRequest("Unsupported place type.");
            var text = query.Trim();
            if (text.Length > 120) text = text[..120];
            var near = lat.HasValue && lng.HasValue
                && lat.Value is >= -90 and <= 90 && lng.Value is >= -180 and <= 180
                && !(lat == 0 && lng == 0);

            try
            {
                var page = await _places.SearchTextAsync(
                    text, FindFields, near ? new MapCircle(lat!.Value, lng!.Value, 50000) : null,
                    null, cancellationToken, includedType: string.IsNullOrEmpty(type) ? null : type, pageSize: 5);

                var baseUrl = PlacePhotoLinks.BaseUrl(Request);
                var results = page.Places
                    .Where(p => !string.IsNullOrEmpty(p.Id))
                    .Take(5)
                    .Select(p =>
                    {
                        var photo = p.Photos?.FirstOrDefault(ph => GooglePlacesClient.IsPhotoName(ph.Name));
                        return new
                        {
                            placeId = p.Id,
                            name = p.Name,
                            vicinity = p.FormattedAddress ?? "",
                            lat = p.Location?.Latitude,
                            lng = p.Location?.Longitude,
                            rating = p.Rating,
                            userRatingsTotal = p.UserRatingCount,
                            types = p.Types ?? new List<string>(),
                            photoUrl = photo == null ? null : PlacePhotoLinks.Proxy(baseUrl, photo.Name!, GooglePlacesClient.PhotoWidth),
                        };
                    })
                    .ToList();
                return Ok(results);
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to search places in Google Places API.");
            }
        }

        private const string FindFields = "id,displayName,formattedAddress,location,rating,userRatingCount,types,photos";

        /// <summary>
        /// A place's name and position only (the cheap lookup): for the website
        /// when it has a place id but nothing else. 404 when Google no longer
        /// knows the place.
        /// </summary>
        [HttpGet("place")]
        public async Task<IActionResult> Place([FromQuery] string placeId, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(placeId) || placeId.Length > 512)
                return BadRequest("placeId query parameter is required.");
            try
            {
                var place = await _places.GetPlaceAsync(placeId.Trim(), "id,displayName,location", cancellationToken);
                if (place == null) return NotFound();
                return Ok(new
                {
                    placeId = place.Id,
                    name = place.Name,
                    lat = place.Location?.Latitude,
                    lng = place.Location?.Longitude,
                });
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve the place from Google Places API.");
            }
        }

        /// <summary>
        /// Get a place's main photo straight from its Google place id, so the
        /// client needs no details lookup first. Not stored here or by the
        /// client (no-store): Google's terms don't allow it.
        /// 404 when the place has no photo; 502 when Google can't be reached.
        /// </summary>
        [HttpGet("place-photo")]
        [EnableRateLimiting(RateLimits.Photos)]
        public async Task<IActionResult> PlacePhoto(
            [FromQuery] string placeId,
            [FromQuery] int maxWidth = 800,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(placeId) || placeId.Length > 512)
                return BadRequest("placeId query parameter is required.");
            if (_samplePhotos)
                return SamplePhoto(placeId.Trim(), maxWidth);

            try
            {
                var photo = await _placePhotos.GetPhotoAsync(placeId.Trim(), cancellationToken);
                if (photo == null)
                {
                    Response.Headers.CacheControl = "no-store";
                    return NotFound();
                }

                Response.Headers.CacheControl = "no-store";
                if (photo.Credit != null)
                {
                    // Shown with the photo. Escaped: headers are ASCII only.
                    Response.Headers["X-Photo-Credit"] = Uri.EscapeDataString(photo.Credit.Name);
                    if (photo.Credit.Url != null)
                        Response.Headers["X-Photo-Credit-Url"] = Uri.EscapeDataString(photo.Credit.Url);
                }
                return File(photo.Bytes, photo.ContentType);
            }
            catch (HttpRequestException)
            {
                Response.Headers.CacheControl = "no-store";
                return StatusCode(502, "Failed to retrieve photo from Google Places API.");
            }
        }

        /// <summary>
        /// Get a place photo by its Google photo name (places/…/photos/…), as
        /// handed out in photo links and the nearby list. Always 800 wide: Google
        /// charges for each size. Old legacy references get 404 (the app shows
        /// its placeholder and has a fresh link next time).
        /// </summary>
        [HttpGet("photo")]
        [EnableRateLimiting(RateLimits.Photos)]
        public async Task<IActionResult> Photo(
            [FromQuery] string reference,
            [FromQuery(Name = "photo_reference")] string photoReference,
            [FromQuery] int maxWidth = 400,
            CancellationToken cancellationToken = default)
        {
            // Links we hand out use photo_reference (see PlacePhotoLinks);
            // older ones use reference.
            reference = string.IsNullOrWhiteSpace(reference) ? photoReference : reference;
            if (string.IsNullOrWhiteSpace(reference))
                return BadRequest("Photo reference is required.");
            maxWidth = Math.Clamp(maxWidth, 50, 1600);
            if (_samplePhotos)
                return SamplePhoto(reference, maxWidth);

            Response.Headers.CacheControl = "no-store";
            try
            {
                var photo = await _places.DownloadPhotoAsync(reference.Trim(), cancellationToken);
                return photo == null ? NotFound() : File(photo.Bytes, photo.ContentType);
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve photo from Google Places API.");
            }
        }

        // Local testing only. Not kept by the phone, so real photos return as
        // soon as the switch is off.
        private IActionResult SamplePhoto(string key, int maxWidth)
        {
            Response.Headers.CacheControl = "no-store";
            return Redirect(SamplePhotos.UrlFor(key, Math.Clamp(maxWidth, 50, 1600)));
        }

        [HttpGet("places")]
        public async Task<IActionResult> GetByCategory([FromQuery] string placeId, [FromQuery] string category, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(placeId))
                return BadRequest("placeId query parameter is required.");
            if (string.IsNullOrWhiteSpace(category))
                return BadRequest("category query parameter is required. Valid values: restaurants, stays, attractions, activities.");

            try
            {
                var result = await _placesService.SearchByCategory(placeId, category, cancellationToken);

                return Ok(result);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve data from Google Places API.");
            }
        }

        /// <summary>
        /// Get themed destinations for a home-screen category (beaches, mountains,
        /// cities, historical, islands, wildlife). When lat/lng are supplied:
        /// real places of that kind near the user, nearest first, each with its
        /// distance (`near` = the user's city name, for the search). Otherwise
        /// a global search.
        /// </summary>
        [HttpGet("by-category")]
        public async Task<IActionResult> ByCategory([FromQuery] string theme, [FromQuery] double? lat, [FromQuery] double? lng, [FromQuery] string near, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(theme))
                return BadRequest("theme query parameter is required.");

            try
            {
                var biased = lat.HasValue && lng.HasValue && !(lat == 0 && lng == 0);
                if (biased)
                    return Ok(await _placesService.SearchThemeNearby(theme, lat.Value, lng.Value, near, cancellationToken));

                var result = await _placesService.SearchByTheme(theme, lat, lng, cancellationToken);

                return Ok(result);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve data from Google Places API.");
            }
        }

        /// <summary>
        /// Paged places inside a destination, for "See all" and "Search in X".
        /// Give one of: query (free text, e.g. "biryani"), filter (e.g. "Cafes")
        /// or category (restaurants | stays | attractions | activities).
        /// page 0, 1 or 2 (20 a page from Google, up to 60 in all).
        /// </summary>
        [HttpGet("places/search")]
        public async Task<IActionResult> SearchInDestination(
            [FromQuery] string placeId,
            [FromQuery] string? category,
            [FromQuery] string? filter,
            [FromQuery] string? query,
            [FromQuery] int page,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(placeId))
                return BadRequest("placeId query parameter is required.");
            if (!string.IsNullOrWhiteSpace(query) && query.Trim().Length < 2)
                return BadRequest("Query must be at least 2 characters.");

            try
            {
                var result = await _placesService.SearchInDestination(placeId, category, filter, query, page, cancellationToken);
                return Ok(result);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve places from Google Places API.");
            }
        }

        [HttpGet("filter")]
        public async Task<IActionResult> Filter([FromQuery] string placeId, [FromQuery] string filter, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(placeId))
                return BadRequest("placeId query parameter is required.");
            if (string.IsNullOrWhiteSpace(filter))
                return BadRequest("filter query parameter is required.");

            try
            {
                var result = await _placesService.SearchByFilter(placeId, filter, cancellationToken);

                return Ok(result);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve data from Google Places API.");
            }
        }

        [HttpGet("details")]
        public async Task<IActionResult> Details([FromQuery] string placeId, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(placeId))
                return BadRequest("placeId query parameter is required.");

            try
            {
                var result = await _placesService.GetPlaceDetails(placeId, cancellationToken);

                return Ok(result);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve data from Google Places API.");
            }
        }
    }
}
