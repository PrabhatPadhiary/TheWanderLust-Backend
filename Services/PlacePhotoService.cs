#nullable enable
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using TheWanderLustWebAPI.Settings;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>A place photo ready to send to the client.</summary>
    public sealed record PlacePhoto(byte[] Bytes, string ContentType, PhotoCredit? Credit = null);

    /// <summary>
    /// Turns a Google place id straight into its main photo, so clients only
    /// need one image URL per place (no details lookup first).
    ///
    /// Nothing is kept: Google's terms allow storing place ids, not photos or
    /// photo references. Clients hold a photo in memory while they're open.
    /// </summary>
    public class PlacePhotoService
    {
        // One size whatever the app asks for (older versions ask for several):
        // Google charges for each size of the same photo.
        private const int PhotoWidth = 800;

        private readonly HttpClient _httpClient;
        private readonly GooglePlacesSettings _settings;
        private readonly ILogger<PlacePhotoService> _logger;

        public PlacePhotoService(
            IHttpClientFactory httpClientFactory,
            IOptions<GooglePlacesSettings> settings,
            ILogger<PlacePhotoService> logger)
        {
            _httpClient = httpClientFactory.CreateClient(nameof(PlacePhotoService));
            _settings = settings.Value;
            _logger = logger;
        }

        /// <summary>
        /// Returns the place's main photo, or null when the place has no photo.
        /// Throws HttpRequestException when Google can't be reached.
        /// </summary>
        public async Task<PlacePhoto?> GetPhotoAsync(string placeId, CancellationToken cancellationToken)
        {
            var info = await FindPhotoAsync(placeId, cancellationToken);
            if (string.IsNullOrEmpty(info?.PhotoReference))
                return null;

            var photo = await TryDownloadAsync(info.PhotoReference, cancellationToken)
                ?? throw new HttpRequestException($"Google photo request failed for place {placeId}.");
            return photo with { Credit = PhotoCredit.From(info.HtmlAttributions) };
        }

        private async Task<GooglePhoto?> FindPhotoAsync(string placeId, CancellationToken cancellationToken)
        {
            // Only the photos field: far lighter than the full details request.
            var url = $"{_settings.BaseUrl}/details/json?place_id={Uri.EscapeDataString(placeId)}&fields=photos&key={_settings.ApiKey}";
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();

            var content = await response.Content.ReadFromJsonAsync<GooglePlaceDetailsResponse>(cancellationToken: cancellationToken);
            if (content?.Status is not ("OK" or "ZERO_RESULTS" or "NOT_FOUND" or "INVALID_REQUEST"))
            {
                // Quota, key or server problems: report a failure rather than
                // "no photo".
                _logger.LogWarning("Place details for {PlaceId} returned status {Status}", placeId, content?.Status);
                throw new HttpRequestException($"Place details returned {content?.Status ?? "no response"}.");
            }

            return content.Result?.Photos?.FirstOrDefault();
        }

        private async Task<PlacePhoto?> TryDownloadAsync(string reference, CancellationToken cancellationToken)
        {
            var url = $"{_settings.BaseUrl}/photo?maxwidth={PhotoWidth}&photo_reference={Uri.EscapeDataString(reference)}&key={_settings.ApiKey}";
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Google photo returned {Status}", (int)response.StatusCode);
                return null;
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
            // Google answers expired references with an error page, not an image.
            if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                return null;

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return bytes.Length == 0 ? null : new PlacePhoto(bytes, contentType);
        }
    }
}
