#nullable enable
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using TheWanderLustWebAPI.Settings;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>One day of a forecast, as the app shows it.</summary>
    public record WeatherDay(
        string Date,          // "2026-12-10", the place's own calendar day
        string Sky,           // clear | partly | cloudy | rain | storm | snow | fog
        string? Text,         // Google's words, e.g. "Light rain"
        string NightSky,
        double? High,
        double? Low,
        int? RainChance,      // daytime, percent
        string? Sunrise,      // RFC 3339
        string? Sunset);

    // FetchedAt: when it came from Google (ISO, UTC). Google's terms limit how
    // long it may be kept: the app drops it after that too.
    public record WeatherForecast(string? TimeZone, List<WeatherDay> Days, string FetchedAt);

    public record WeatherNow(string Sky, string? Text, double? Temp, bool IsDaytime, string? At, string FetchedAt);

    /// <summary>
    /// Google Weather, called as little as possible: results are kept in
    /// memory per place (rounded to ~1 km, so everyone on a trip shares them)
    /// for hours, two requests for the same place at once make one call, and
    /// a failure (quota reached, no key, Google down) is remembered for a
    /// while instead of being retried on every open.
    ///
    /// Budget (Google's free 10,000 a month, capped per day in the Console):
    /// forecast 10 days in one call, kept 6 hours; "now" kept 50 minutes and
    /// only asked for trips happening today.
    ///
    /// Google's terms (Service Specific Terms 22.2.1): current conditions may
    /// be kept one hour, daily forecasts 24 hours. Both well inside here; the
    /// app is sent FetchedAt and drops its saved copy by the same limits.
    /// </summary>
    public class WeatherService
    {
        private static readonly TimeSpan ForecastFor = TimeSpan.FromHours(6);
        private static readonly TimeSpan NowFor = TimeSpan.FromMinutes(50); // Google allows 1 hour
        private static readonly TimeSpan FailedFor = TimeSpan.FromMinutes(20);

        private readonly HttpClient _http;
        private readonly IMemoryCache _cache;
        private readonly GoogleWeatherSettings _settings;
        private readonly ILogger<WeatherService> _logger;
        private static readonly ConcurrentDictionary<string, Task<object?>> InFlight = new();

        public WeatherService(HttpClient http, IMemoryCache cache, IOptions<GoogleWeatherSettings> settings, ILogger<WeatherService> logger)
        {
            _http = http;
            _cache = cache;
            _settings = settings.Value;
            _logger = logger;
        }

        public bool Enabled => !string.IsNullOrWhiteSpace(_settings.ApiKey);

        private static string PlaceKey(double lat, double lng) =>
            string.Create(CultureInfo.InvariantCulture, $"{Math.Round(lat, 2)},{Math.Round(lng, 2)}");

        public Task<WeatherForecast?> GetForecastAsync(double lat, double lng, CancellationToken ct) =>
            Cached<WeatherForecast>($"weather:days:{PlaceKey(lat, lng)}", ForecastFor, () => FetchForecast(lat, lng, ct));

        public Task<WeatherNow?> GetNowAsync(double lat, double lng, CancellationToken ct) =>
            Cached<WeatherNow>($"weather:now:{PlaceKey(lat, lng)}", NowFor, () => FetchNow(lat, lng, ct));

        private async Task<T?> Cached<T>(string key, TimeSpan keepFor, Func<Task<T?>> fetch) where T : class
        {
            if (!Enabled) return null;
            if (_cache.TryGetValue(key, out Box? box)) return box!.Value as T;

            // One call per place at a time; the others wait for it.
            var task = InFlight.GetOrAdd(key, _ => Task.Run(async () =>
            {
                try
                {
                    var value = await fetch();
                    _cache.Set(key, new Box(value), value == null ? FailedFor : keepFor);
                    return (object?)value;
                }
                finally
                {
                    InFlight.TryRemove(key, out Task<object?>? _);
                }
            }));
            return await task as T;
        }

        // Remembers a failure (null) too.
        private sealed record Box(object? Value);

        private async Task<WeatherForecast?> FetchForecast(double lat, double lng, CancellationToken ct)
        {
            var url = string.Create(CultureInfo.InvariantCulture,
                $"{_settings.BaseUrl}/forecast/days:lookup?key={Uri.EscapeDataString(_settings.ApiKey)}&location.latitude={lat}&location.longitude={lng}&days=10&pageSize=10");
            using var doc = await Get(url, "forecast", ct);
            if (doc == null) return null;
            var root = doc.RootElement;

            var days = new List<WeatherDay>();
            if (root.TryGetProperty("forecastDays", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in list.EnumerateArray())
                {
                    if (!d.TryGetProperty("displayDate", out var dd)) continue;
                    var date = $"{Int(dd, "year"):0000}-{Int(dd, "month"):00}-{Int(dd, "day"):00}";
                    var day = d.TryGetProperty("daytimeForecast", out var dp) ? dp : default;
                    var night = d.TryGetProperty("nighttimeForecast", out var np) ? np : default;
                    // Japan / South Korea: one forecast for the whole day.
                    if (day.ValueKind != JsonValueKind.Object && d.TryGetProperty("fullDayForecast", out var fp)) day = night = fp;
                    var type = ConditionType(day);
                    days.Add(new WeatherDay(
                        date,
                        SkyFor(type),
                        ConditionText(day),
                        SkyFor(ConditionType(night)),
                        Degrees(d, "maxTemperature"),
                        Degrees(d, "minTemperature"),
                        day.ValueKind == JsonValueKind.Object && day.TryGetProperty("precipitation", out var pr)
                            && pr.TryGetProperty("probability", out var pb) && pb.TryGetProperty("percent", out var pc)
                            && pc.TryGetInt32(out var pct) ? pct : null,
                        d.TryGetProperty("sunEvents", out var se) ? Str(se, "sunriseTime") : null,
                        d.TryGetProperty("sunEvents", out var se2) ? Str(se2, "sunsetTime") : null));
                }
            }
            var tz = root.TryGetProperty("timeZone", out var z) ? Str(z, "id") : null;
            return new WeatherForecast(tz, days, Stamp());
        }

        private async Task<WeatherNow?> FetchNow(double lat, double lng, CancellationToken ct)
        {
            var url = string.Create(CultureInfo.InvariantCulture,
                $"{_settings.BaseUrl}/currentConditions:lookup?key={Uri.EscapeDataString(_settings.ApiKey)}&location.latitude={lat}&location.longitude={lng}");
            using var doc = await Get(url, "now", ct);
            if (doc == null) return null;
            var root = doc.RootElement;
            var cond = root.TryGetProperty("weatherCondition", out var wc) ? wc : default;
            var type = cond.ValueKind == JsonValueKind.Object ? Str(cond, "type") : null;
            return new WeatherNow(
                SkyFor(type),
                cond.ValueKind == JsonValueKind.Object && cond.TryGetProperty("description", out var de) ? Str(de, "text") : null,
                Degrees(root, "temperature"),
                !root.TryGetProperty("isDaytime", out var dt) || dt.ValueKind != JsonValueKind.False,
                Str(root, "currentTime"),
                Stamp());
        }

        // Whole seconds: phones read "2026-12-06T07:00:00Z" everywhere.
        private static string Stamp() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        private async Task<JsonDocument?> Get(string url, string what, CancellationToken ct)
        {
            try
            {
                // Not the caller's token: a closed app shouldn't waste a paid call.
                using var res = await _http.GetAsync(url, CancellationToken.None);
                if (!res.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Weather {What} failed: {Status}", what, (int)res.StatusCode);
                    return null;
                }
                await using var body = await res.Content.ReadAsStreamAsync(CancellationToken.None);
                return await JsonDocument.ParseAsync(body, cancellationToken: CancellationToken.None);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Weather {What} failed", what);
                return null;
            }
        }

        /// <summary>Google's many condition types, down to the skies the app draws.</summary>
        public static string SkyFor(string? type)
        {
            var t = (type ?? "").ToUpperInvariant();
            if (t.Length == 0 || t == "TYPE_UNSPECIFIED") return "partly";
            if (t.Contains("THUNDER") || t.Contains("LIGHTNING") || (t.Contains("STORM") && !t.Contains("SNOW"))) return "storm";
            if (t.Contains("SNOW") || t.Contains("SLEET") || t.Contains("HAIL")) return "snow";
            if (t.Contains("RAIN") || t.Contains("SHOWER")) return "rain";
            if (t.Contains("FOG")) return "fog";
            if (t == "CLEAR" || t == "MOSTLY_CLEAR" || t == "VERY_HOT") return "clear";
            if (t == "PARTLY_CLOUDY" || t == "WINDY" || t.StartsWith("CLEAR") || t.Contains("PERIODICALLY_CLEAR") || t.Contains("CLEAR_LATER")) return "partly";
            if (t.Contains("CLOUDY")) return "cloudy";
            return "partly";
        }

        private static string? ConditionType(JsonElement part) =>
            part.ValueKind == JsonValueKind.Object && part.TryGetProperty("weatherCondition", out var wc) ? Str(wc, "type") : null;

        private static string? ConditionText(JsonElement part) =>
            part.ValueKind == JsonValueKind.Object && part.TryGetProperty("weatherCondition", out var wc)
                && wc.TryGetProperty("description", out var de) ? Str(de, "text") : null;

        private static double? Degrees(JsonElement e, string name) =>
            e.TryGetProperty(name, out var t) && t.TryGetProperty("degrees", out var d) && d.TryGetDouble(out var v)
                ? Math.Round(v, 1) : null;

        private static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static int Int(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
    }
}
