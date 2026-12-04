using System.Text.Json.Serialization;

namespace TheWanderLustWebAPI.Services
{
    internal class GoogleAddressResponse
    {
        [JsonPropertyName("status")]
        public string Status { get; set; }

        [JsonPropertyName("result")]
        public GoogleAddressResult Result { get; set; }
    }

    internal class GoogleAddressResult
    {
        [JsonPropertyName("address_components")]
        public List<GoogleAddressComponent> AddressComponents { get; set; }
    }

    internal class GoogleAddressComponent
    {
        [JsonPropertyName("long_name")]
        public string LongName { get; set; }

        [JsonPropertyName("short_name")]
        public string ShortName { get; set; }

        [JsonPropertyName("types")]
        public List<string> Types { get; set; }
    }

    internal class GooglePlacesApiResponse
    {
        [JsonPropertyName("status")]
        public string Status { get; set; }

        [JsonPropertyName("result")]
        public GooglePlaceResult Result { get; set; }
    }

    internal class GoogleNearbySearchResponse
    {
        [JsonPropertyName("status")]
        public string Status { get; set; }

        [JsonPropertyName("results")]
        public List<GoogleNearbyResult> Results { get; set; }
    }

    internal class GoogleTextSearchResponse
    {
        [JsonPropertyName("status")]
        public string Status { get; set; }

        [JsonPropertyName("results")]
        public List<GoogleTextSearchResult> Results { get; set; }

        // Set when Google has another page (20 more) for the same query.
        [JsonPropertyName("next_page_token")]
        public string NextPageToken { get; set; }
    }

    internal class GoogleTextSearchResult
    {
        [JsonPropertyName("place_id")]
        public string PlaceId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("formatted_address")]
        public string FormattedAddress { get; set; }

        [JsonPropertyName("rating")]
        public double? Rating { get; set; }

        [JsonPropertyName("user_ratings_total")]
        public int? UserRatingsTotal { get; set; }

        [JsonPropertyName("price_level")]
        public int? PriceLevel { get; set; }

        [JsonPropertyName("geometry")]
        public GoogleGeometry Geometry { get; set; }

        [JsonPropertyName("photos")]
        public List<GooglePhoto> Photos { get; set; }

        [JsonPropertyName("types")]
        public List<string> Types { get; set; }
    }

    internal class GoogleNearbyResult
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
        public GoogleGeometry Geometry { get; set; }

        [JsonPropertyName("photos")]
        public List<GooglePhoto> Photos { get; set; }

        [JsonPropertyName("types")]
        public List<string> Types { get; set; }
    }

    internal class GooglePlaceResult
    {
        [JsonPropertyName("place_id")]
        public string PlaceId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("formatted_address")]
        public string FormattedAddress { get; set; }

        [JsonPropertyName("geometry")]
        public GoogleGeometry Geometry { get; set; }
    }

    internal class GooglePlaceDetailsResponse
    {
        [JsonPropertyName("status")]
        public string Status { get; set; }

        [JsonPropertyName("result")]
        public GooglePlaceDetailResult Result { get; set; }
    }

    internal class GooglePlaceDetailResult
    {
        [JsonPropertyName("place_id")]
        public string PlaceId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("formatted_address")]
        public string FormattedAddress { get; set; }

        [JsonPropertyName("formatted_phone_number")]
        public string FormattedPhoneNumber { get; set; }

        [JsonPropertyName("url")]
        public string Url { get; set; }

        [JsonPropertyName("website")]
        public string Website { get; set; }

        /// <summary>Takes reservations (Google's "reservable"); null when unknown.</summary>
        [JsonPropertyName("reservable")]
        public bool? Reservable { get; set; }

        [JsonPropertyName("rating")]
        public double? Rating { get; set; }

        [JsonPropertyName("user_ratings_total")]
        public int? UserRatingsTotal { get; set; }

        [JsonPropertyName("price_level")]
        public int? PriceLevel { get; set; }

        [JsonPropertyName("geometry")]
        public GoogleGeometry Geometry { get; set; }

        [JsonPropertyName("photos")]
        public List<GooglePhoto> Photos { get; set; }

        [JsonPropertyName("reviews")]
        public List<GoogleReview> Reviews { get; set; }

        [JsonPropertyName("opening_hours")]
        public GoogleOpeningHours OpeningHours { get; set; }
    }

    internal class GoogleReview
    {
        [JsonPropertyName("author_name")]
        public string AuthorName { get; set; }

        [JsonPropertyName("author_url")]
        public string AuthorUrl { get; set; }

        [JsonPropertyName("profile_photo_url")]
        public string ProfilePhotoUrl { get; set; }

        [JsonPropertyName("rating")]
        public int Rating { get; set; }

        [JsonPropertyName("text")]
        public string Text { get; set; }

        [JsonPropertyName("relative_time_description")]
        public string RelativeTimeDescription { get; set; }
    }

    internal class GoogleOpeningHours
    {
        [JsonPropertyName("open_now")]
        public bool? OpenNow { get; set; }

        [JsonPropertyName("weekday_text")]
        public List<string> WeekdayText { get; set; }
    }

    internal class GoogleGeometry
    {
        [JsonPropertyName("location")]
        public GoogleLocation Location { get; set; }

        // The area the place covers (a city, a country), on details lookups.
        [JsonPropertyName("viewport")]
        public GoogleViewport Viewport { get; set; }
    }

    internal class GoogleViewport
    {
        [JsonPropertyName("northeast")]
        public GoogleLocation Northeast { get; set; }

        [JsonPropertyName("southwest")]
        public GoogleLocation Southwest { get; set; }
    }

    internal class GoogleLocation
    {
        [JsonPropertyName("lat")]
        public double Lat { get; set; }

        [JsonPropertyName("lng")]
        public double Lng { get; set; }
    }

    internal class GooglePhoto
    {
        // Who took it: a link, e.g. <a href="https://maps.google.com/maps/contrib/1">Asha</a>
        [JsonPropertyName("html_attributions")]
        public List<string> HtmlAttributions { get; set; }

        [JsonPropertyName("photo_reference")]
        public string PhotoReference { get; set; }

        [JsonPropertyName("width")]
        public int Width { get; set; }

        [JsonPropertyName("height")]
        public int Height { get; set; }
    }
}
