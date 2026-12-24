using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheWanderLustWebAPI.Models
{
    /// <summary>
    /// An agency trip's package details, the part of an agency's PDF that a
    /// friends' trip doesn't have: the price, what's included and what isn't,
    /// pickup, the people to call (driver, guide) and the terms. Shown to
    /// customers on the trip and its public link. Stored as JSON on the trip
    /// (Trip.PackageJson): it's read and saved whole, never queried.
    /// </summary>
    public class TripPackage
    {
        public decimal? Price { get; set; }
        /// <summary>"₹", "$"...</summary>
        public string? Currency { get; set; }
        /// <summary>What the price is for: "person", "couple" or "group".</summary>
        public string? PriceUnit { get; set; }
        public List<string>? Included { get; set; }
        public List<string>? Excluded { get; set; }
        public string? PickupPoint { get; set; }
        /// <summary>"HH:mm".</summary>
        public string? PickupTime { get; set; }
        public List<TripPackageContact>? Contacts { get; set; }
        /// <summary>Payment and cancellation terms, anything else.</summary>
        public string? Terms { get; set; }

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public static TripPackage? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try { return JsonSerializer.Deserialize<TripPackage>(json, Json); }
            catch (JsonException) { return null; }
        }

        /// <summary>Tidied and limited; null when there's nothing in it (the column is cleared).</summary>
        public static string? Serialize(TripPackage? p)
        {
            var clean = Clean(p);
            return clean == null ? null : JsonSerializer.Serialize(clean, Json);
        }

        public static TripPackage? Clean(TripPackage? p)
        {
            if (p == null) return null;
            var unit = p.PriceUnit?.Trim().ToLowerInvariant();
            var clean = new TripPackage
            {
                Price = p.Price is > 0 and < 100_000_000 ? Math.Round(p.Price.Value, 2) : null,
                Currency = Text(p.Currency, 5),
                PriceUnit = unit is "person" or "couple" or "group" ? unit : null,
                Included = List(p.Included),
                Excluded = List(p.Excluded),
                PickupPoint = Text(p.PickupPoint, 200),
                PickupTime = p.PickupTime != null && TimeOnly.TryParseExact(p.PickupTime.Trim(), "HH:mm", out var t)
                    ? t.ToString("HH:mm") : null,
                Contacts = p.Contacts?
                    .Select(c => new TripPackageContact
                    {
                        Role = Text(c?.Role, 40),
                        Name = Text(c?.Name, 80),
                        Phone = Phone(c?.Phone),
                    })
                    .Where(c => c.Name != null || c.Phone != null)
                    .Take(5)
                    .ToList() is { Count: > 0 } contacts ? contacts : null,
                Terms = Text(p.Terms, 2000),
            };
            if (clean.Price == null) { clean.Currency = null; clean.PriceUnit = null; }
            var empty = clean.Price == null && clean.Included == null && clean.Excluded == null
                && clean.PickupPoint == null && clean.PickupTime == null && clean.Contacts == null && clean.Terms == null;
            return empty ? null : clean;
        }

        private static string? Text(string? s, int max)
        {
            var t = s?.Trim();
            if (string.IsNullOrEmpty(t)) return null;
            return t.Length > max ? t[..max] : t;
        }

        private static List<string>? List(List<string>? items)
        {
            var list = items?
                .Select(i => Text(i, 120))
                .Where(i => i != null)
                .Select(i => i!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(30)
                .ToList();
            return list is { Count: > 0 } ? list : null;
        }

        /// <summary>Digits, spaces, + - ( ): as typed, for tapping to call.</summary>
        private static string? Phone(string? s)
        {
            var t = new string((s ?? "").Where(ch => char.IsDigit(ch) || ch is '+' or ' ' or '-' or '(' or ')').ToArray()).Trim();
            return t.Count(char.IsDigit) >= 5 ? (t.Length > 25 ? t[..25] : t) : null;
        }
    }

    public class TripPackageContact
    {
        /// <summary>"Driver", "Guide", "Trip coordinator"... as the agency puts it.</summary>
        public string? Role { get; set; }
        public string? Name { get; set; }
        public string? Phone { get; set; }
    }
}
