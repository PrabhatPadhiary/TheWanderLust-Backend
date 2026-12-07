using Microsoft.Extensions.Caching.Memory;
using TheWanderLustWebAPI.Models.Dtos;

namespace TheWanderLustWebAPI.Services
{
    public class GooglePlacesService : IGooglePlacesService
    {
        private readonly GooglePlacesClient _places;
        private readonly IMemoryCache _cache;
        // Google's terms don't allow keeping its results, so lists and details
        // are fetched each time (the app holds them while it's open). Only what
        // one visit needs between its own requests is held, for minutes.
        private static readonly TimeSpan VisitDuration = TimeSpan.FromMinutes(5);

        // Fields each request asks Google for (Places API New field masks).
        // They set the price: ask only for what's shown.
        // Lists: rating and review count are needed to rank and filter.
        private const string ListFields = "id,displayName,formattedAddress,location,rating,userRatingCount,priceLevel,types,photos";
        private const string AreaFields = "displayName,location,viewport";
        // reservable is an Enterprise + Atmosphere field like rating and
        // reviews (already requested), so it adds no cost.
        private const string DetailsFields = "id,displayName,formattedAddress,nationalPhoneNumber,websiteUri,rating,userRatingCount,priceLevel,location,photos,reviews,regularOpeningHours,currentOpeningHours,reservable,googleMapsUri";

        public GooglePlacesService(GooglePlacesClient places, IMemoryCache cache, IHttpContextAccessor httpContextAccessor)
        {
            _places = places;
            _cache = cache;
            _httpContextAccessor = httpContextAccessor;
        }

        private readonly IHttpContextAccessor _httpContextAccessor;

        // Photo link for clients: our proxy (never Google's URL, which needs
        // the API key). Built from the current request's host.
        private string PhotoLink(string reference, int maxWidth = 800)
        {
            var request = _httpContextAccessor.HttpContext?.Request;
            var baseUrl = request != null ? PlacePhotoLinks.BaseUrl(request) : "";
            return PlacePhotoLinks.Proxy(baseUrl, reference, maxWidth);
        }

        public async Task<List<PlaceDto>> SearchByFilter(string placeId, string filter, CancellationToken cancellationToken = default)        {
            if (string.IsNullOrWhiteSpace(placeId))
                throw new ArgumentException("Place ID cannot be null or empty.", nameof(placeId));
            if (string.IsNullOrWhiteSpace(filter))
                throw new ArgumentException("Filter cannot be null or empty.", nameof(filter));

            var area = await ResolveDestinationAsync(placeId, cancellationToken);
            if (string.IsNullOrWhiteSpace(area?.Name))
                return new List<PlaceDto>();

            var query = $"top {filter} in {area.Name}";
            return await TextSearchPlaces(query, cancellationToken, area: area);
        }

        // Supported categories: restaurants | stays | attractions | activities
        private static readonly Dictionary<string, string> CategoryQueryMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["restaurants"] = "best restaurants in {0}",
            ["stays"]        = "best hotels and stays in {0}",
            ["attractions"]  = "top tourist attractions in {0}",
            ["activities"]   = "top things to do in {0}",
        };

        public async Task<List<PlaceDto>> SearchByCategory(string placeId, string category, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(placeId))
                throw new ArgumentException("Place ID cannot be null or empty.", nameof(placeId));

            if (!CategoryQueryMap.TryGetValue(category?.Trim() ?? "", out var queryTemplate))
                throw new ArgumentException($"Invalid category '{category}'. Valid values: restaurants, stays, attractions, activities.");

            var area = await ResolveDestinationAsync(placeId, cancellationToken);
            if (string.IsNullOrWhiteSpace(area?.Name))
                return new List<PlaceDto>();

            var query = string.Format(queryTemplate, area.Name);
            return await TextSearchPlaces(query, cancellationToken, area: area);
        }

        // ── Keeping a destination's lists inside the destination ──
        // Text Search matches names too: "best restaurants in Tokyo" can bring
        // back a popular "Tokyo ..." restaurant in Bengaluru. So searches for a
        // destination are biased to where it is, and anything outside its area
        // (Google's viewport for it, padded for places just over the edge) is
        // dropped. Bumping the version refreshes cached lists after a change.
        private const string AreaCacheVersion = "a1";

        // A destination's name, centre and the box it covers (null when unknown).
        private sealed record DestinationArea(
            string Name, double? Lat, double? Lng,
            double? South, double? West, double? North, double? East);

        private async Task<DestinationArea> ResolveDestinationAsync(string placeId, CancellationToken cancellationToken)
        {
            var cacheKey = $"destination_area_{placeId}";
            if (_cache.TryGetValue(cacheKey, out DestinationArea cachedArea))
                return cachedArea;

            var result = await _places.GetPlaceAsync(placeId, AreaFields, cancellationToken);
            if (string.IsNullOrWhiteSpace(result?.Name))
                return null;

            var location = result.Location;
            var viewport = result.Viewport;
            var area = new DestinationArea(
                result.Name,
                location?.Latitude, location?.Longitude,
                viewport?.Low?.Latitude, viewport?.Low?.Longitude,
                viewport?.High?.Latitude, viewport?.High?.Longitude);

            _cache.Set(cacheKey, area, VisitDuration);
            return area;
        }

        private static double DistanceKm(double lat1, double lng1, double lat2, double lng2)
        {
            static double Rad(double d) => d * Math.PI / 180;
            var dLat = Rad(lat2 - lat1);
            var dLng = Rad(lng2 - lng1);
            var h = Math.Pow(Math.Sin(dLat / 2), 2)
                + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Pow(Math.Sin(dLng / 2), 2);
            return 2 * 6371 * Math.Asin(Math.Sqrt(h));
        }

        // Google's location bias: the destination's centre and (at most 50 km,
        // Google's limit) the distance to its corner.
        private static MapCircle AreaBias(DestinationArea area)
        {
            if (area?.Lat == null || area.Lng == null)
                return null;
            var radiusKm = 50.0;
            if (area.North != null && area.East != null)
                radiusKm = Math.Clamp(DistanceKm(area.Lat.Value, area.Lng.Value, area.North.Value, area.East.Value), 5, 50);
            return new MapCircle(area.Lat.Value, area.Lng.Value, (int)(radiusKm * 1000));
        }

        // Whether a result is inside the destination: its viewport padded by a
        // quarter of its size (at least ~25 km), else within 60 km of its centre.
        private static bool InArea(DestinationArea area, NewPlace r)
        {
            var at = r.Location;
            if (area == null || at == null)
                return true;

            if (area.South != null && area.North != null && area.West != null && area.East != null)
            {
                const double minPad = 0.25; // degrees, ~25 km
                var latPad = Math.Max(minPad, (area.North.Value - area.South.Value) * 0.25);
                if (at.Latitude < area.South.Value - latPad || at.Latitude > area.North.Value + latPad)
                    return false;

                var west = area.West.Value;
                var east = area.East.Value;
                // A box across the 180th meridian (Fiji): measure across it.
                var width = east >= west ? east - west : east + 360 - west;
                var lngPad = Math.Max(minPad, width * 0.25);
                if (width + 2 * lngPad >= 360)
                    return true;
                var offset = ((at.Longitude - (west - lngPad)) % 360 + 360) % 360;
                return offset <= width + 2 * lngPad;
            }

            if (area.Lat != null && area.Lng != null)
                return DistanceKm(area.Lat.Value, area.Lng.Value, at.Latitude, at.Longitude) <= 60;
            return true;
        }

        // Supported home-screen themes. Queries are intentionally broad so Text
        // Search returns inspirational destinations rather than single POIs.
        private static readonly Dictionary<string, string> ThemeQueryMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["beaches"]    = "best beach destinations",
            ["mountains"]  = "best mountain destinations",
            ["cities"]     = "best cities to visit",
            ["historical"] = "best historical places to visit",
            ["islands"]    = "best island destinations",
            ["wildlife"]   = "best wildlife and safari destinations",
        };

        // ── "Near you" for a home-screen category ─────────────────────────────
        // Real places of that kind around the user, nearest first: "<kind> to
        // visit from <city>" through Text Search, then filtered hard — wrong
        // types (travel agents, resorts, restaurants called "... Beach"), names
        // that don't match the kind, little-known spots and anything too far
        // are dropped, and near-duplicates (the same hill listed twice) merged.
        // Cities have no "near you" list: you're already in one.
        private record NearbyTheme(
            string Query,
            int MaxKm,
            int MinReviews,
            string[] Kinds,
            System.Text.RegularExpressions.Regex NameMustMatch = null,
            string[] ExtraExcludedTypes = null);

        private static System.Text.RegularExpressions.Regex Rx(string pattern) =>
            new(pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly Dictionary<string, NearbyTheme> NearbyThemeMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["beaches"] = new("best beaches to visit from {0}", 800, 200,
                new[] { "natural_feature", "tourist_attraction", "park", "beach" },
                Rx(@"\bbeach")),
            ["mountains"] = new("hill stations to visit from {0}", 400, 500,
                new[] { "natural_feature", "tourist_attraction", "park", "hiking_area", "mountain_peak" }),
            ["historical"] = new("historical places to visit from {0}", 400, 1000,
                new[] { "tourist_attraction", "museum", "place_of_worship", "hindu_temple", "church", "mosque", "historical_landmark", "historical_place", "monument", "cultural_landmark" },
                ExtraExcludedTypes: new[] { "park", "amusement_park", "aquarium" }),
            ["islands"] = new("islands to visit from {0}", 1200, 300,
                new[] { "natural_feature", "tourist_attraction", "locality", "colloquial_area", "archipelago" },
                Rx(@"\b(island|islands|isle|dweep|dvip)\b")),
            ["wildlife"] = new("national parks to visit from {0}", 500, 200,
                new[] { "park", "zoo", "tourist_attraction", "natural_feature", "national_park", "wildlife_park", "wildlife_refuge" },
                Rx(@"national park|tiger|reserve|sanctuary|safari|forest|wildlife")),
        };

        // Types that mark a business rather than a place to go.
        private static readonly HashSet<string> BusinessTypes = new(StringComparer.Ordinal)
        {
            "travel_agency", "lodging", "store", "real_estate_agency", "restaurant", "food", "cafe", "bar",
            "car_rental", "gym", "school", "university", "health", "finance", "general_contractor",
            "moving_company", "car_dealer", "shopping_mall", "clothing_store", "spa", "night_club",
            "insurance_agency", "local_government_office", "campground", "rv_park", "storage",
            "veterinary_care", "transit_station",
        };

        // Names that give away a business or a charity, whatever its types say.
        private static readonly System.Text.RegularExpressions.Regex BusinessName =
            Rx(@"\b(pet|rescue|rehab\w*|ngo|foundation|trip|trips|tour|tours|travels?|holidays?|adventures?|trek\w*|resorts?|stays?|homestay|camps?)\b");

        public async Task<List<PlaceDto>> SearchThemeNearby(string theme, double lat, double lng, string near, CancellationToken cancellationToken = default)
        {
            if (!NearbyThemeMap.TryGetValue(theme?.Trim() ?? "", out var cfg))
                throw new ArgumentException($"No nearby list for theme '{theme}'. Valid values: {string.Join(", ", NearbyThemeMap.Keys)}.");

            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var place = string.IsNullOrWhiteSpace(near)
                ? $"{lat.ToString("F3", inv)},{lng.ToString("F3", inv)}"
                : near.Trim();
            if (place.Length > 80) place = place[..80];

            // No location bias: it pulls in small local matches; "from <city>"
            // in the query already anchors the search.
            var content = await _places.SearchTextAsync(string.Format(cfg.Query, place), ListFields, null, null, cancellationToken);

            var candidates = new List<(PlaceDto Dto, int Reviews)>();
            foreach (var r in content.Places)
            {
                if (r.Location == null || string.IsNullOrWhiteSpace(r.Name)) continue;
                var types = r.Types ?? new List<string>();
                if (types.Any(BusinessTypes.Contains)) continue;
                if (cfg.ExtraExcludedTypes != null && types.Any(cfg.ExtraExcludedTypes.Contains)) continue;
                if (!types.Any(cfg.Kinds.Contains)) continue;
                if (BusinessName.IsMatch(r.Name)) continue;
                if (cfg.NameMustMatch != null && !cfg.NameMustMatch.IsMatch(r.Name)) continue;
                var reviews = r.UserRatingCount ?? 0;
                if (reviews < cfg.MinReviews || (r.Rating ?? 0) < 3.8) continue;

                var dto = ToPlaceDto(r);
                dto.DistanceKm = Math.Round(HaversineKm(lat, lng, r.Location.Latitude, r.Location.Longitude), 1);
                candidates.Add((dto, reviews));
            }

            // Merge near-duplicates (within 2 km): keep the better-known one.
            var kept = new List<(PlaceDto Dto, int Reviews)>();
            foreach (var c in candidates.OrderByDescending(c => c.Reviews))
            {
                var g = c.Dto.Geometry;
                if (kept.Any(k => HaversineKm(k.Dto.Geometry.Latitude, k.Dto.Geometry.Longitude, g.Latitude, g.Longitude) < 2))
                    continue;
                kept.Add(c);
            }

            var ordered = kept.Select(k => k.Dto).OrderBy(p => p.DistanceKm).ToList();
            // Within reach first; if nothing is, the few nearest anyway (the app
            // says how far they are).
            var within = ordered.Where(p => p.DistanceKm <= cfg.MaxKm).Take(12).ToList();
            var results = within.Count > 0 ? within : ordered.Take(3).ToList();

            return results;
        }

        private static double HaversineKm(double lat1, double lng1, double lat2, double lng2)
        {
            const double R = 6371;
            double Rad(double d) => d * Math.PI / 180;
            var dLat = Rad(lat2 - lat1);
            var dLng = Rad(lng2 - lng1);
            var h = Math.Pow(Math.Sin(dLat / 2), 2)
                + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Pow(Math.Sin(dLng / 2), 2);
            return 2 * R * Math.Asin(Math.Sqrt(h));
        }

        public async Task<List<PlaceDto>> SearchByTheme(string theme, double? lat = null, double? lng = null, CancellationToken cancellationToken = default)
        {
            if (!ThemeQueryMap.TryGetValue(theme?.Trim() ?? "", out var query))
                throw new ArgumentException($"Invalid theme '{theme}'. Valid values: {string.Join(", ", ThemeQueryMap.Keys)}.");

            var hasBias = lat.HasValue && lng.HasValue && !(lat == 0 && lng == 0);
            return await TextSearchPlaces(query, cancellationToken, hasBias ? lat : null, hasBias ? lng : null);
        }

        private async Task<List<PlaceDto>> TextSearchPlaces(string query, CancellationToken cancellationToken, double? lat = null, double? lng = null, DestinationArea area = null)
        {
            // The destination's area, else an optional bias to the user: Text
            // Search still returns strong results beyond the radius, so this
            // nudges toward the user's region without producing an empty list
            // the way strict Nearby Search would.
            var bias = AreaBias(area)
                ?? (lat.HasValue && lng.HasValue ? new MapCircle(lat.Value, lng.Value, 50000) : null);

            var content = await _places.SearchTextAsync(query, ListFields, bias, null, cancellationToken);
            return MapTextSearchResults(content.Places, area);
        }

        // Curated lists (the destination page preview): well-known places only.
        private List<PlaceDto> MapTextSearchResults(List<NewPlace> places, DestinationArea area = null)
        {
            return places
                .Where(r => InArea(area, r))
                .Where(r => r.Rating >= 4.0 && r.UserRatingCount >= 500)
                .OrderByDescending(PlaceScore)
                .Take(8)
                .Select(ToPlaceDto)
                .ToList();
        }

        // Rating weighted by how many people rated it.
        private static double PlaceScore(NewPlace r) =>
            (r.Rating ?? 0) * Math.Log10((r.UserRatingCount ?? 0) + 1);

        private PhotoDto ToPhotoDto(NewPhoto p)
        {
            var credit = PhotoCredit.FromAuthors(p.AuthorAttributions);
            return new PhotoDto { Url = PhotoLink(p.Name), CreditName = credit?.Name, CreditUrl = credit?.Url };
        }

        private List<PhotoDto> PhotosOf(NewPlace r, int max) =>
            r.Photos?.Where(p => GooglePlacesClient.IsPhotoName(p.Name)).Take(max).Select(ToPhotoDto).ToList()
                ?? new List<PhotoDto>();

        private static GeometryDto GeometryOf(NewPlace r) =>
            r.Location != null
                ? new GeometryDto { Latitude = r.Location.Latitude, Longitude = r.Location.Longitude }
                : null;

        private PlaceDto ToPlaceDto(NewPlace r) => new PlaceDto
        {
            PlaceId = r.Id,
            Name = r.Name,
            Vicinity = r.FormattedAddress,
            Rating = r.Rating,
            UserRatingsTotal = r.UserRatingCount,
            PriceLevel = r.PriceLevelNumber,
            Types = r.Types ?? new List<string>(),
            Geometry = GeometryOf(r),
            Photos = PhotosOf(r, 1)
        };

        // ── Paged search inside a destination ("See all", "Search in X") ──
        // Google Text Search returns 20 results a page and at most 3 pages (60).
        // Each page is cached for the usual duration; the token for the next
        // page is short-lived (Google expires them), so it is kept briefly and
        // re-fetched from the previous page when missing.
        private const int MaxPages = 3;
        private static readonly TimeSpan PageTokenLifetime = TimeSpan.FromMinutes(2);

        public async Task<PagedPlacesDto> SearchInDestination(
            string placeId, string? category, string? filter, string? query, int page,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(placeId))
                throw new ArgumentException("Place ID cannot be null or empty.", nameof(placeId));
            page = Math.Clamp(page, 0, MaxPages - 1);

            var area = await ResolveDestinationAsync(placeId, cancellationToken);
            var placeName = area?.Name;
            if (string.IsNullOrWhiteSpace(placeName))
                return new PagedPlacesDto { Page = page };

            // A search with a category ("See all food" → search) stays in that
            // category: a word added so Google looks for that kind of place,
            // then only results of that kind are kept (see InScope).
            var scope = !string.IsNullOrWhiteSpace(query) ? ScopeOf(category) : null;

            string text;
            if (!string.IsNullOrWhiteSpace(query))
                text = $"{query.Trim()}{ScopeHint(scope, query)} in {placeName}";
            else if (!string.IsNullOrWhiteSpace(filter))
                text = $"top {filter.Trim()} in {placeName}";
            else if (CategoryQueryMap.TryGetValue(category?.Trim() ?? "", out var template))
                text = string.Format(template, placeName);
            else
                throw new ArgumentException("Give a query, a filter or a category (restaurants, stays, attractions, activities).");

            var key = $"destinations_paged_{AreaCacheVersion}_{placeId}_{text.ToLowerInvariant()}";

            var response = await FetchTextSearchPage(text, key, page, area, cancellationToken);
            var result = new PagedPlacesDto
            {
                Page = page,
                // Light quality bar: hide unrated and barely-reviewed places,
                // but keep smaller, newer ones the curated lists leave out.
                Places = response.Places
                    .Where(r => InArea(area, r))
                    .Where(r => scope == null || InScope(scope, r.Types))
                    .Where(r => (r.Rating ?? 0) >= 3.8 && (r.UserRatingCount ?? 0) >= 20)
                    .OrderByDescending(PlaceScore)
                    .Select(ToPlaceDto)
                    .ToList(),
                HasMore = page < MaxPages - 1 && !string.IsNullOrEmpty(response.NextPageToken),
            };
            return result;
        }

        // ── Searching inside one category ("See all food in Goa" → search) ──

        private static readonly string[] FoodTypes = { "restaurant", "cafe", "bar", "bakery", "food", "meal_takeaway", "meal_delivery" };
        private static readonly string[] StayTypes = { "lodging", "campground", "rv_park" };
        private static readonly string[] ShopTypes = { "store", "clothing_store", "jewelry_store", "shoe_store", "electronics_store", "furniture_store", "home_goods_store", "supermarket", "convenience_store" };

        /// <summary>"food" | "stays" | "activities" from the app's category, or null.</summary>
        private static string? ScopeOf(string? category) => category?.Trim().ToLowerInvariant() switch
        {
            "restaurants" or "food" => "food",
            "stays" => "stays",
            "activities" or "attractions" => "activities",
            _ => null,
        };

        /// <summary>
        /// A word that steers Google to the kind of place ("Taj" → "Taj hotel"),
        /// unless the search already says what it is ("cafe", "resort").
        /// </summary>
        private static string ScopeHint(string? scope, string query)
        {
            // Whole words only ("theatre" doesn't say "eat").
            var words = System.Text.RegularExpressions.Regex.Split(query.ToLowerInvariant(), @"[^\p{L}\p{N}]+").ToHashSet();
            bool Says(params string[] list) => list.Any(words.Contains);
            return scope switch
            {
                "food" when !Says("restaurant", "restaurants", "cafe", "cafes", "café", "food", "bar", "bars", "bakery", "dhaba", "pub", "bistro", "kitchen", "brunch", "breakfast", "lunch", "dinner") => " restaurant",
                "stays" when !Says("hotel", "hotels", "resort", "resorts", "hostel", "hostels", "stay", "stays", "villa", "villas", "inn", "lodge", "homestay", "guesthouse", "guest", "camp", "bnb", "suites") => " hotel",
                _ => "",
            };
        }

        /// <summary>
        /// Whether a place is of the category, from its Google types. A place
        /// that is lodging is always a stay (a hotel with a restaurant is not
        /// "food"); "things to do" is anything that isn't a stay, food or a
        /// plain shop.
        /// </summary>
        private static bool InScope(string scope, List<string>? types)
        {
            types ??= new List<string>();
            bool Has(string[] set) => types.Any(set.Contains);
            var stay = Has(StayTypes);
            return scope switch
            {
                "stays" => stay,
                "food" => !stay && Has(FoodTypes),
                "activities" => !stay && !Has(FoodTypes)
                    && !(Has(ShopTypes) && !types.Contains("shopping_mall") && !types.Contains("tourist_attraction")),
                _ => true,
            };
        }

        // Raw page `page` of a text search. Pages after the first need the
        // token from the page before, so a missing token re-fetches that page.
        private async Task<TextSearchPage> FetchTextSearchPage(string text, string key, int page, DestinationArea area, CancellationToken cancellationToken)
        {
            string token = null;
            if (page > 0 && !_cache.TryGetValue($"{key}_t{page}", out token))
            {
                var previous = await FetchTextSearchPage(text, key, page - 1, area, cancellationToken);
                token = previous.NextPageToken;
                if (string.IsNullOrEmpty(token))
                    return new TextSearchPage(new List<NewPlace>(), null);
            }

            // Later pages must repeat the original query and bias alongside
            // the token. A token Google hasn't made valid yet is answered with
            // 400: wait and retry a couple of times.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var content = await _places.SearchTextAsync(text, ListFields, AreaBias(area), page > 0 ? token : null, cancellationToken);
                    if (!string.IsNullOrEmpty(content.NextPageToken))
                        _cache.Set($"{key}_t{page + 1}", content.NextPageToken, PageTokenLifetime);
                    return content;
                }
                catch (HttpRequestException ex) when (page > 0 && attempt < 2 && ex.StatusCode == System.Net.HttpStatusCode.BadRequest)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken);
                }
            }
        }

        public async Task<PlaceDetailsDto> GetPlaceDetails(string placeId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(placeId))
                throw new ArgumentException("Place ID cannot be null or empty.", nameof(placeId));

            var place = await _places.GetPlaceAsync(placeId, DetailsFields, cancellationToken);
            return MapToPlaceDetailsDto(place);
        }

        public async Task<string> GetPlaceCity(string placeId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(placeId)) return "";

            try
            {
                // addressComponents only: the cheapest Place Details request.
                var place = await _places.GetPlaceAsync(placeId, "addressComponents", cancellationToken);
                // No place: it's gone; don't keep asking. (Quota / server
                // trouble throws: try again later.)
                return place == null ? "" : CityFrom(place.AddressComponents);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        public async Task<FoundCoordinates> GetPlaceCoordinates(string placeId, CancellationToken cancellationToken = default)
        {
            try
            {
                var place = await _places.GetPlaceAsync(placeId, "location", cancellationToken);
                return new FoundCoordinates(place?.Location?.Latitude, place?.Location?.Longitude);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        /// <summary>
        /// The city from Google's address parts: the locality, else the UK-style
        /// postal town, else the district / region. Tokyo's wards come back as
        /// their own "cities", so they're folded into Tokyo.
        /// </summary>
        private static string CityFrom(List<NewAddressComponent> parts)
        {
            if (parts == null || parts.Count == 0) return "";
            string Find(string type) =>
                parts.FirstOrDefault(p => p.Types?.Contains(type) == true)?.LongText?.Trim() ?? "";

            var country = parts.FirstOrDefault(p => p.Types?.Contains("country") == true)?.ShortText;
            var region = Find("administrative_area_level_1");
            if (country == "JP" && region == "Tokyo") return "Tokyo";

            foreach (var type in new[] { "locality", "postal_town", "administrative_area_level_2", "administrative_area_level_1" })
            {
                var name = Find(type);
                if (name.Length > 0) return name;
            }
            return "";
        }

        // Photos per place page. Google gives up to 10, but each one the app or
        // website loads is a paid request.
        private const int MaxDetailPhotos = 3;

        private PlaceDetailsDto MapToPlaceDetailsDto(NewPlace result)
        {
            if (result == null)
                return new PlaceDetailsDto();

            var weekdays = result.RegularOpeningHours?.WeekdayDescriptions ?? result.CurrentOpeningHours?.WeekdayDescriptions;
            var openNow = result.CurrentOpeningHours?.OpenNow ?? result.RegularOpeningHours?.OpenNow;

            return new PlaceDetailsDto
            {
                PlaceId = result.Id,
                Name = result.Name,
                FormattedAddress = result.FormattedAddress,
                FormattedPhoneNumber = result.NationalPhoneNumber,
                Website = result.WebsiteUri,
                GoogleMapsUrl = result.GoogleMapsUri,
                Reservable = result.Reservable,
                Rating = result.Rating,
                UserRatingsTotal = result.UserRatingCount,
                PriceLevel = result.PriceLevelNumber,
                Geometry = GeometryOf(result),
                Photos = PhotosOf(result, MaxDetailPhotos),
                Reviews = result.Reviews?.Select(r => new ReviewDto
                {
                    AuthorName = r.AuthorAttribution?.DisplayName,
                    AuthorUrl = PhotoCredit.SafeUrl(r.AuthorAttribution?.Uri),
                    ProfilePhotoUrl = PhotoCredit.SafeUrl(r.AuthorAttribution?.PhotoUri),
                    Rating = (int)Math.Round(r.Rating ?? 0),
                    Text = r.Text?.Text,
                    RelativeTimeDescription = r.RelativePublishTimeDescription
                }).ToList() ?? new List<ReviewDto>(),
                OpeningHours = weekdays != null || openNow != null
                    ? new OpeningHoursDto
                    {
                        OpenNow = openNow,
                        WeekdayText = weekdays ?? new List<string>()
                    }
                    : null
            };
        }
    }
}
