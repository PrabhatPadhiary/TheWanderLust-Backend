using System.Text.RegularExpressions;
using TheWanderLustWebAPI.Models;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Google place photo links, without our API key.
    ///
    /// Google's photo URL needs the key in its query string, so a link like
    /// that must never reach a browser or the app. Clients get a link to our
    /// own photo proxy instead (/api/Destinations/photo), which adds the key on
    /// the server:
    ///   https://&lt;api host&gt;/api/Destinations/photo?photo_reference=…&amp;maxWidth=800
    /// The parameter is called photo_reference so apps that read the reference
    /// out of the link keep working.
    /// </summary>
    public static class PlacePhotoLinks
    {
        public const string ProxyPath = "/api/Destinations/photo";

        // A Google place photo URL inside text or JSON (where "&" may be
        // escaped as &), up to the closing quote / whitespace.
        private static readonly Regex GooglePhotoUrl = new(
            @"https://maps\.googleapis\.com/maps/api/place/photo\?[^""\s<>]*",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Our proxy link for a photo reference.</summary>
        public static string Proxy(string apiBaseUrl, string reference, int maxWidth = 800) =>
            $"{apiBaseUrl}{ProxyPath}?photo_reference={Uri.EscapeDataString(reference)}&maxWidth={maxWidth}";

        /// <summary>This API's public base URL (scheme + host), from the request.</summary>
        public static string BaseUrl(HttpRequest request) =>
            $"{request.Scheme}://{request.Host}{request.PathBase}";

        /// <summary>Link to a place's main photo, from its id alone (looked up when it loads).</summary>
        public static string ForPlace(HttpRequest request, string placeId) =>
            string.IsNullOrWhiteSpace(placeId)
                ? null
                : $"{BaseUrl(request)}/api/Destinations/place-photo?placeId={Uri.EscapeDataString(placeId)}&maxWidth=800";

        /// <summary>
        /// For storing: null for any link to a Google photo (its terms allow
        /// keeping the place id, not the photo or its reference). Other pictures
        /// are unchanged.
        /// </summary>
        public static string ForStoring(string url) =>
            string.IsNullOrWhiteSpace(url) || IsGooglePhoto(url) ? null : url;

        private static bool IsGooglePhoto(string url) =>
            !url.StartsWith("http", StringComparison.OrdinalIgnoreCase) // a bare reference
            || Contains(url)
            || url.Contains(ProxyPath + "?", StringComparison.OrdinalIgnoreCase)
            || url.Contains("/api/Destinations/place-photo?", StringComparison.OrdinalIgnoreCase)
            || url.Contains("googleusercontent.com/place", StringComparison.OrdinalIgnoreCase);

        /// <summary>A trip's cover: its own picture, else its main stop's photo. Needs Destinations loaded.</summary>
        public static string Cover(HttpRequest request, Trip trip) =>
            ForStoring(trip.CoverPhotoUrl) ?? ForPlace(request, MainStopId(trip));

        /// <summary>The Google id of the primary stop, else of the first (older trips).</summary>
        public static string MainStopId(Trip trip) =>
            (trip.Destinations.FirstOrDefault(d => d.Id == trip.PrimaryDestinationId)
                ?? trip.Destinations.OrderBy(d => d.Order).ThenBy(d => d.CreatedAt).FirstOrDefault())?.GooglePlaceId;

        /// <summary>True if the text has a Google photo link to rewrite.</summary>
        public static bool Contains(string text) =>
            text != null && text.Contains("maps.googleapis.com/maps/api/place/photo", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Replace every Google photo link in a JSON response with our proxy
        /// link. Links without a usable reference are dropped to "".
        /// </summary>
        public static string RewriteJson(string json, string apiBaseUrl) =>
            GooglePhotoUrl.Replace(json, m =>
            {
                var parts = Parse(m.Value);
                return parts == null ? "" : Proxy(apiBaseUrl, parts.Value.Reference, parts.Value.Width);
            });

        private static (string Reference, int Width)? Parse(string url)
        {
            if (!url.StartsWith("https://maps.googleapis.com/maps/api/place/photo", StringComparison.OrdinalIgnoreCase))
                return null;
            var query = url.Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase);
            var q = query.IndexOf('?');
            if (q < 0) return null;

            string reference = null;
            var width = 800;
            foreach (var pair in query[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                var name = pair[..eq];
                var value = Uri.UnescapeDataString(pair[(eq + 1)..]);
                if (name.Equals("photo_reference", StringComparison.OrdinalIgnoreCase) || name.Equals("photoreference", StringComparison.OrdinalIgnoreCase))
                    reference = value;
                else if (name.Equals("maxwidth", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var w))
                    width = Math.Clamp(w, 50, 1600);
            }
            return string.IsNullOrWhiteSpace(reference) ? null : (reference, width);
        }
    }
}
