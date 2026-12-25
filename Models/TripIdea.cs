#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheWanderLustWebAPI.Models
{
    /// <summary>
    /// What a trip idea (a ready-made trip) shows beyond the plan itself: its
    /// photos (our own, not Google's), when to go, the pace, how to get from
    /// one stop to the next, and a title, line and photo for each day.
    /// Stored as JSON on the trip (Trip.IdeaJson), written from
    /// Data/ready-made-trips.json by ReadyMadeSeeder at every start.
    /// </summary>
    public class TripIdea
    {
        /// <summary>"Nov – Feb".</summary>
        public string? BestTime { get; set; }
        /// <summary>"Easy", "Moderate", "Packed".</summary>
        public string? Pace { get; set; }
        /// <summary>About what it costs a person (stays, food, local travel; getting there extra).</summary>
        public TripIdeaCost? Cost { get; set; }
        /// <summary>The header's photos, first one the cover.</summary>
        public List<TripIdeaPhoto> Photos { get; set; } = new();
        /// <summary>Per stop, in route order: how to get there from the one before ("3 h drive"); null for the first.</summary>
        public List<string?> Legs { get; set; } = new();
        /// <summary>Per day (Day 1 first).</summary>
        public List<TripIdeaDay> Days { get; set; } = new();

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public static TripIdea? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try { return JsonSerializer.Deserialize<TripIdea>(json, Json); }
            catch (JsonException) { return null; }
        }

        public string ToJson() => JsonSerializer.Serialize(this, Json);
    }

    /// <summary>A rough range per person, in rupees: { min: 12000, max: 22000 }.</summary>
    public class TripIdeaCost
    {
        public int Min { get; set; }
        public int Max { get; set; }
    }

    public class TripIdeaPhoto
    {
        public string Url { get; set; } = "";
        /// <summary>Who took it and its licence, shown on the photo ("Jane Doe, CC BY-SA 4.0").</summary>
        public string? Credit { get; set; }
    }

    public class TripIdeaDay
    {
        /// <summary>"Snow at Sissu and Solang".</summary>
        public string? Title { get; set; }
        /// <summary>A line or two about the day.</summary>
        public string? Summary { get; set; }
        public TripIdeaPhoto? Photo { get; set; }
    }
}
