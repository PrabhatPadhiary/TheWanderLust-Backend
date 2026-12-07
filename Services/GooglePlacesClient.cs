#nullable enable
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using TheWanderLustWebAPI.Settings;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>A circle on the map, for location bias and restriction.</summary>
    public sealed record MapCircle(double Lat, double Lng, double RadiusMetres);

    /// <summary>One page of a text search.</summary>
    public sealed record TextSearchPage(List<NewPlace> Places, string? NextPageToken);

    /// <summary>
    /// The one way this API talks to Google Places: Places API (New),
    /// places.googleapis.com/v1. Every request names the fields it wants
    /// (the field mask), and those fields decide the price, so each caller
    /// asks only for what it shows.
    ///
    /// Each method has its own quota in the Cloud console (Place Photos,
    /// Text Search, Place Details, ...), so photos can be capped on their own.
    ///
    /// Errors: a place that no longer exists comes back as null; anything else
    /// that isn't a real answer (quota, key, Google down) throws
    /// HttpRequestException, so callers never mistake a failure for "nothing".
    /// </summary>
    public class GooglePlacesClient
    {
        public const string ApiUrl = "https://places.googleapis.com/v1";
        public const string HttpClientName = "GooglePlaces";

        /// <summary>
        /// The one photo width used everywhere: Google charges for each size of
        /// the same photo, so the app and website only ever ask for this one.
        /// </summary>
        public const int PhotoWidth = 800;

        // Google's photo names: places/{placeId}/photos/{photoId}. Anything else
        // (such as an old legacy photo reference) is refused before calling Google.
        private static readonly Regex PhotoName = new(
            @"^places/[A-Za-z0-9_-]+/photos/[A-Za-z0-9_-]+$", RegexOptions.Compiled);

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly GooglePlacesSettings _settings;
        private readonly ILogger<GooglePlacesClient> _logger;

        public GooglePlacesClient(
            IHttpClientFactory httpClientFactory,
            IOptions<GooglePlacesSettings> settings,
            ILogger<GooglePlacesClient> logger)
        {
            _httpClientFactory = httpClientFactory;
            _settings = settings.Value;
            _logger = logger;
        }

        private HttpClient Http => _httpClientFactory.CreateClient(HttpClientName);

        public static bool IsPhotoName(string? value) =>
            !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 && PhotoName.IsMatch(value);

        // ── Place details ────────────────────────────────────────────────

        /// <summary>
        /// One place with the given fields (comma-separated, e.g. "location").
        /// Null when Google no longer knows the place.
        /// </summary>
        public async Task<NewPlace?> GetPlaceAsync(string placeId, string fields, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"{ApiUrl}/places/{Uri.EscapeDataString(placeId)}?languageCode=en");
            Authorize(request, fields);

            using var response = await Http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                // A malformed / unknown place id is "gone". A bad request for any
                // other reason (an invalid key also answers 400) is a failure.
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (body.Contains("place id", StringComparison.OrdinalIgnoreCase))
                    return null;
                throw Failure("Place Details", response.StatusCode, body);
            }
            await EnsureOkAsync(response, "Place Details", cancellationToken);
            return await response.Content.ReadFromJsonAsync<NewPlace>(Json, cancellationToken);
        }

        // ── Text Search ──────────────────────────────────────────────────

        /// <summary>
        /// One page (up to 20) of a text search. fields are place fields
        /// ("id,displayName"); later pages pass the token from the page before
        /// and must repeat the same query and bias. includedType: only places
        /// of that Google type (e.g. "restaurant").
        /// </summary>
        public async Task<TextSearchPage> SearchTextAsync(
            string query, string fields, MapCircle? bias, string? pageToken, CancellationToken cancellationToken,
            string? includedType = null, int pageSize = 20)
        {
            var body = new
            {
                textQuery = query,
                languageCode = "en",
                pageSize,
                includedType,
                pageToken = string.IsNullOrEmpty(pageToken) ? null : pageToken,
                locationBias = bias == null ? null : new { circle = Circle(bias) },
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiUrl}/places:searchText")
            {
                Content = JsonContent.Create(body, options: Json),
            };
            Authorize(request, PlacesMask(fields) + ",nextPageToken");

            using var response = await Http.SendAsync(request, cancellationToken);
            await EnsureOkAsync(response, "Text Search", cancellationToken);
            var content = await response.Content.ReadFromJsonAsync<PlacesResponse>(Json, cancellationToken);
            return new TextSearchPage(content?.Places ?? new List<NewPlace>(), content?.NextPageToken);
        }

        // ── Nearby Search ────────────────────────────────────────────────

        /// <summary>Up to 20 places of one type inside the circle, most popular first.</summary>
        public async Task<List<NewPlace>> SearchNearbyAsync(
            string type, MapCircle area, string fields, CancellationToken cancellationToken)
        {
            var body = new
            {
                includedTypes = new[] { type },
                maxResultCount = 20,
                languageCode = "en",
                locationRestriction = new { circle = Circle(area) },
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiUrl}/places:searchNearby")
            {
                Content = JsonContent.Create(body, options: Json),
            };
            Authorize(request, PlacesMask(fields));

            using var response = await Http.SendAsync(request, cancellationToken);
            await EnsureOkAsync(response, "Nearby Search", cancellationToken);
            var content = await response.Content.ReadFromJsonAsync<PlacesResponse>(Json, cancellationToken);
            return content?.Places ?? new List<NewPlace>();
        }

        // ── Autocomplete ─────────────────────────────────────────────────

        /// <summary>
        /// Place predictions for what's been typed. regionsOnly: cities, areas
        /// and countries only. within: only places inside that circle.
        /// </summary>
        public async Task<List<PlacePrediction>> AutocompleteAsync(
            string input, bool regionsOnly, MapCircle? within, CancellationToken cancellationToken)
        {
            var body = new
            {
                input,
                languageCode = "en",
                includedPrimaryTypes = regionsOnly ? new[] { "(regions)" } : null,
                locationRestriction = within == null ? null : Restriction(within),
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiUrl}/places:autocomplete")
            {
                Content = JsonContent.Create(body, options: Json),
            };
            Authorize(request, "suggestions.placePrediction.placeId,suggestions.placePrediction.text,suggestions.placePrediction.structuredFormat,suggestions.placePrediction.types");

            using var response = await Http.SendAsync(request, cancellationToken);
            await EnsureOkAsync(response, "Autocomplete", cancellationToken);
            var content = await response.Content.ReadFromJsonAsync<AutocompleteResponse>(Json, cancellationToken);
            return content?.Suggestions?
                .Select(s => s.PlacePrediction)
                .Where(p => p != null && !string.IsNullOrEmpty(p.PlaceId))
                .Select(p => p!)
                .ToList() ?? new List<PlacePrediction>();
        }

        // ── Photos ───────────────────────────────────────────────────────

        /// <summary>
        /// A photo's image at PhotoWidth, kept nowhere. Null when the photo no
        /// longer exists (or the name isn't a photo name); throws when Google
        /// can't be reached or the quota is used up.
        /// </summary>
        public async Task<PlacePhoto?> DownloadPhotoAsync(string photoName, CancellationToken cancellationToken)
        {
            if (!IsPhotoName(photoName))
                return null;

            // skipHttpRedirect: Google answers with the image's address instead
            // of redirecting, so our key is never sent to the image host.
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"{ApiUrl}/{photoName}/media?maxWidthPx={PhotoWidth}&skipHttpRedirect=true");
            Authorize(request, null);

            using var response = await Http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
            {
                _logger.LogInformation("Google photo {Status}: no longer available", (int)response.StatusCode);
                return null;
            }
            await EnsureOkAsync(response, "Place Photo", cancellationToken);

            var media = await response.Content.ReadFromJsonAsync<PhotoMedia>(Json, cancellationToken);
            if (string.IsNullOrEmpty(media?.PhotoUri))
                return null;

            using var image = await Http.GetAsync(media.PhotoUri, cancellationToken);
            if (!image.IsSuccessStatusCode)
                throw new HttpRequestException($"Google photo image returned {(int)image.StatusCode}.", null, image.StatusCode);

            var contentType = image.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
            if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                return null;
            var bytes = await image.Content.ReadAsByteArrayAsync(cancellationToken);
            return bytes.Length == 0 ? null : new PlacePhoto(bytes, contentType);
        }

        // ── Helpers ──────────────────────────────────────────────────────

        private void Authorize(HttpRequestMessage request, string? fieldMask)
        {
            request.Headers.Add("X-Goog-Api-Key", _settings.ApiKey);
            if (!string.IsNullOrEmpty(fieldMask))
                request.Headers.Add("X-Goog-FieldMask", fieldMask);
        }

        // "id,displayName" → "places.id,places.displayName"
        private static string PlacesMask(string fields) =>
            string.Join(",", fields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(f => "places." + f));

        private static object Circle(MapCircle c) => new
        {
            center = new { latitude = c.Lat, longitude = c.Lng },
            radius = Math.Clamp(c.RadiusMetres, 1, 50000), // Google's limit
        };

        // Autocomplete accepts a circle up to 50 km; a wider area becomes the
        // box around the circle.
        private static object Restriction(MapCircle c)
        {
            if (c.RadiusMetres <= 50000)
                return new { circle = Circle(c) };

            var latDelta = c.RadiusMetres / 111_320.0;
            var cos = Math.Cos(c.Lat * Math.PI / 180);
            var lngDelta = cos < 0.01 ? 180 : c.RadiusMetres / (111_320.0 * cos);
            var south = Math.Max(-90, c.Lat - latDelta);
            var north = Math.Min(90, c.Lat + latDelta);
            double west, east;
            if (lngDelta >= 180) { west = -180; east = 180; }
            else
            {
                // Wrapped into -180..180; west > east means across the 180th meridian.
                west = Wrap(c.Lng - lngDelta);
                east = Wrap(c.Lng + lngDelta);
            }
            return new
            {
                rectangle = new
                {
                    low = new { latitude = south, longitude = west },
                    high = new { latitude = north, longitude = east },
                },
            };
        }

        private static double Wrap(double lng) => ((lng + 180) % 360 + 360) % 360 - 180;

        private async Task EnsureOkAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken)
        {
            if (response.IsSuccessStatusCode) return;
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw Failure(what, response.StatusCode, body);
        }

        private HttpRequestException Failure(string what, HttpStatusCode status, string body)
        {
            // Google's error text names the problem (quota, key restriction...);
            // it never contains the key.
            var detail = body.Length > 300 ? body[..300] : body;
            _logger.LogWarning("Google {What} returned {Status}: {Detail}", what, (int)status, detail);
            return new HttpRequestException($"Google {what} returned {(int)status}.", null, status);
        }

        private sealed class PlacesResponse
        {
            public List<NewPlace>? Places { get; set; }
            public string? NextPageToken { get; set; }
        }

        private sealed class AutocompleteResponse
        {
            public List<AutocompleteSuggestion>? Suggestions { get; set; }
        }

        private sealed class AutocompleteSuggestion
        {
            public PlacePrediction? PlacePrediction { get; set; }
        }

        private sealed class PhotoMedia
        {
            public string? PhotoUri { get; set; }
        }
    }

    // ── Places API (New) response shapes (only the fields we ask for) ──────

    public sealed class NewPlace
    {
        public string? Id { get; set; }
        public LocalizedText? DisplayName { get; set; }
        public string? FormattedAddress { get; set; }
        public string? ShortFormattedAddress { get; set; }
        public LatLng? Location { get; set; }
        public PlaceViewport? Viewport { get; set; }
        public double? Rating { get; set; }
        public int? UserRatingCount { get; set; }
        public string? PriceLevel { get; set; }
        public List<string>? Types { get; set; }
        public List<NewPhoto>? Photos { get; set; }
        public string? NationalPhoneNumber { get; set; }
        public string? WebsiteUri { get; set; }
        public string? GoogleMapsUri { get; set; }
        public bool? Reservable { get; set; }
        public List<NewReview>? Reviews { get; set; }
        public NewOpeningHours? RegularOpeningHours { get; set; }
        public NewOpeningHours? CurrentOpeningHours { get; set; }
        public List<NewAddressComponent>? AddressComponents { get; set; }

        [JsonIgnore] public string? Name => DisplayName?.Text;

        /// <summary>0 (free) to 4 (very expensive), as the app has always had it; null when unknown.</summary>
        [JsonIgnore]
        public int? PriceLevelNumber => PriceLevel switch
        {
            "PRICE_LEVEL_FREE" => 0,
            "PRICE_LEVEL_INEXPENSIVE" => 1,
            "PRICE_LEVEL_MODERATE" => 2,
            "PRICE_LEVEL_EXPENSIVE" => 3,
            "PRICE_LEVEL_VERY_EXPENSIVE" => 4,
            _ => null,
        };
    }

    public sealed class LocalizedText
    {
        public string? Text { get; set; }
    }

    public sealed class LatLng
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
    }

    public sealed class PlaceViewport
    {
        public LatLng? Low { get; set; }
        public LatLng? High { get; set; }
    }

    public sealed class NewPhoto
    {
        /// <summary>places/{placeId}/photos/{photoId}: what the photo proxy takes.</summary>
        public string? Name { get; set; }
        public int WidthPx { get; set; }
        public int HeightPx { get; set; }
        public List<AuthorAttribution>? AuthorAttributions { get; set; }
    }

    public sealed class AuthorAttribution
    {
        public string? DisplayName { get; set; }
        public string? Uri { get; set; }
        public string? PhotoUri { get; set; }
    }

    public sealed class NewReview
    {
        public double? Rating { get; set; }
        public LocalizedText? Text { get; set; }
        public string? RelativePublishTimeDescription { get; set; }
        public AuthorAttribution? AuthorAttribution { get; set; }
    }

    public sealed class NewOpeningHours
    {
        public bool? OpenNow { get; set; }
        public List<string>? WeekdayDescriptions { get; set; }
    }

    public sealed class NewAddressComponent
    {
        public string? LongText { get; set; }
        public string? ShortText { get; set; }
        public List<string>? Types { get; set; }
    }

    public sealed class PlacePrediction
    {
        public string? PlaceId { get; set; }
        public LocalizedText? Text { get; set; }
        public StructuredFormat? StructuredFormat { get; set; }
        public List<string>? Types { get; set; }
    }

    public sealed class StructuredFormat
    {
        public LocalizedText? MainText { get; set; }
        public LocalizedText? SecondaryText { get; set; }
    }
}
