using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System.Text.Json.Serialization;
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
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly bool _samplePhotos;

        public DestinationsController(
            IGooglePlacesService placesService,
            PlacePhotoService placePhotos,
            IHttpClientFactory httpClientFactory,
            IOptions<GooglePlacesSettings> placesSettings,
            IWebHostEnvironment environment)
        {
            _placesService = placesService;
            _placePhotos = placePhotos;
            _httpClient = httpClientFactory.CreateClient();
            _apiKey = placesSettings.Value.ApiKey;
            _samplePhotos = environment.IsDevelopment() && placesSettings.Value.UseSamplePhotos;
        }

        /// <summary>
        /// Autocomplete search for destinations. Proxies Google Places Autocomplete API.
        /// </summary>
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
                var typesFilter = allPlaces ? "" : "&types=(regions)";
                var areaFilter = near
                    ? FormattableString.Invariant($"&location={lat!.Value},{lng!.Value}&radius={radiusMetres}&strictbounds=true")
                    : "";
                var url = $"https://maps.googleapis.com/maps/api/place/autocomplete/json?input={Uri.EscapeDataString(query)}{typesFilter}{areaFilter}&key={_apiKey}";
                var response = await _httpClient.GetAsync(url, cancellationToken);
                response.EnsureSuccessStatusCode();

                var data = await response.Content.ReadFromJsonAsync<GoogleAutocompleteResponse>(cancellationToken: cancellationToken);

                object results;
                var predictions = data?.Predictions;
                if (predictions != null)
                {
                    results = predictions.Select(p => new
                    {
                        placeId = p.PlaceId,
                        name = p.StructuredFormatting?.MainText ?? p.Description,
                        description = p.Description,
                        secondary = p.StructuredFormatting?.SecondaryText ?? "",
                        types = p.Types ?? new List<string>()
                    }).ToList();
                }
                else
                {
                    results = new List<object>();
                }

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

        private static bool IsSight(System.Text.Json.JsonElement place)
        {
            if (!place.TryGetProperty("types", out var list)) return true;
            var types = list.EnumerateArray().Select(t => t.GetString() ?? "").ToList();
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
                var url = $"https://maps.googleapis.com/maps/api/place/nearbysearch/json?location={lat},{lng}&radius={radius}&type={type}&key={_apiKey}";
                var response = await _httpClient.GetAsync(url, cancellationToken);
                response.EnsureSuccessStatusCode();

                var rawJson = await response.Content.ReadAsStringAsync(cancellationToken);
                var doc = System.Text.Json.JsonDocument.Parse(rawJson);
                var root = doc.RootElement;

                var results = new List<object>();
                if (root.TryGetProperty("results", out var resultsArray))
                {
                    static bool HasPhoto(System.Text.Json.JsonElement p) =>
                        p.TryGetProperty("photos", out var list) && list.GetArrayLength() > 0;

                    foreach (var place in resultsArray.EnumerateArray()
                        .Where(p => type != "tourist_attraction" || IsSight(p))
                        .OrderByDescending(HasPhoto))
                    {
                        var photoRef = "";
                        if (place.TryGetProperty("photos", out var photos) && photos.GetArrayLength() > 0)
                            photoRef = photos[0].GetProperty("photo_reference").GetString();

                        double placeLat = 0, placeLng = 0;
                        if (place.TryGetProperty("geometry", out var geo) && geo.TryGetProperty("location", out var loc))
                        {
                            placeLat = loc.GetProperty("lat").GetDouble();
                            placeLng = loc.GetProperty("lng").GetDouble();
                        }

                        results.Add(new
                        {
                            placeId = place.GetProperty("place_id").GetString(),
                            name = place.GetProperty("name").GetString(),
                            vicinity = place.TryGetProperty("vicinity", out var v) ? v.GetString() : "",
                            rating = place.TryGetProperty("rating", out var r) ? r.GetDouble() : 0,
                            userRatingsTotal = place.TryGetProperty("user_ratings_total", out var urt) ? urt.GetInt32() : 0,
                            openNow = place.TryGetProperty("opening_hours", out var oh) && oh.TryGetProperty("open_now", out var on)
                                ? on.GetBoolean() : (bool?)null,
                            photoReference = photoRef,
                            lat = placeLat,
                            lng = placeLng
                        });
                    }
                }

                return Ok(all ? results : results.Take(limit));
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, "Failed to retrieve nearby places from Google Places API.");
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
        /// Get a place photo by reference. Proxies Google Places Photo API.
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

            try
            {
                var url = $"https://maps.googleapis.com/maps/api/place/photo?maxwidth={maxWidth}&photo_reference={Uri.EscapeDataString(reference)}&key={_apiKey}";
                var response = await _httpClient.GetAsync(url, cancellationToken);
                response.EnsureSuccessStatusCode();

                var contentType = response.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                var imageBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                Response.Headers.CacheControl = "no-store";
                return File(imageBytes, contentType);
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

    // Models for Google Places Autocomplete response
    public class GoogleAutocompleteResponse
    {
        [JsonPropertyName("predictions")]
        public List<AutocompletePrediction> Predictions { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; }
    }

    public class AutocompletePrediction
    {
        [JsonPropertyName("place_id")]
        public string PlaceId { get; set; }

        [JsonPropertyName("description")]
        public string Description { get; set; }

        [JsonPropertyName("structured_formatting")]
        public StructuredFormatting StructuredFormatting { get; set; }

        [JsonPropertyName("types")]
        public List<string>? Types { get; set; }
    }

    public class StructuredFormatting
    {
        [JsonPropertyName("main_text")]
        public string MainText { get; set; }

        [JsonPropertyName("secondary_text")]
        public string SecondaryText { get; set; }
    }

    // Models for Google Places Nearby Search response
    public class GoogleNearbyResponse
    {
        [JsonPropertyName("results")]
        public List<NearbyPlace> Results { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; }
    }

    public class NearbyPlace
    {
        [JsonPropertyName("place_id")]
        public string PlaceId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("vicinity")]
        public string Vicinity { get; set; }

        [JsonPropertyName("rating")]
        public double? Rating { get; set; }

        [JsonPropertyName("geometry")]
        public NearbyGeometry Geometry { get; set; }

        [JsonPropertyName("photos")]
        public List<NearbyPhoto> Photos { get; set; }
    }

    public class NearbyGeometry
    {
        [JsonPropertyName("location")]
        public NearbyLatLng Location { get; set; }
    }

    public class NearbyLatLng
    {
        [JsonPropertyName("lat")]
        public double Lat { get; set; }

        [JsonPropertyName("lng")]
        public double Lng { get; set; }
    }

    public class NearbyPhoto
    {
        [JsonPropertyName("photo_reference")]
        public string PhotoReference { get; set; }
    }
}
