namespace TheWanderLustWebAPI.Models
{
    public class Trip
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string Name { get; set; }
        public string? Description { get; set; }
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        /// <summary>A picture that isn't Google's, if any; else clients get the main stop's photo (PlacePhotoLinks.Cover).</summary>
        public string? CoverPhotoUrl { get; set; }
        public int TravelersCount { get; set; }
        public string? PrimaryDestination { get; set; }
        // The trip's primary stop (its name and cover photo), chosen separately
        // from the route order. Null on older trips: then the first stop is primary.
        public Guid? PrimaryDestinationId { get; set; }
        public decimal? TotalBudget { get; set; }
        public string? Currency { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; }
        /// <summary>
        /// When the "How was your trip? Share your story" notification went
        /// out (the day after it ended); null until then. See StoryPromptWorker.
        /// </summary>
        public DateTime? StoryPromptSentAt { get; set; }

        /// <summary>
        /// The id in the trip's public link (wayraa.com/t/&lt;id&gt;): anyone with
        /// the link can see the plan, without signing in. Null = no link (the
        /// default). A new id replaces the old link, which then stops working.
        /// </summary>
        public Guid? PublicShareId { get; set; }

        /// <summary>
        /// A trip an agency made for its customers: shows the owner's agency
        /// (AgencyProfile) on it, keeps it simple (no budget or polls; the
        /// checklist is "Essentials"), and anyone with its public link can
        /// join as a viewer for live updates. Set when an agency account
        /// creates a trip; the owner can switch it.
        /// </summary>
        public bool IsAgencyTrip { get; set; }

        /// <summary>
        /// Agency trips: the package details (price, inclusions, pickup,
        /// contacts, terms) as JSON. See <see cref="TripPackage"/>. Null = none.
        /// </summary>
        public string? PackageJson { get; set; }

        /// <summary>
        /// A ready-made trip: a full plan Wayraa made for anyone to look at
        /// and follow (Explore's "Ready-made trips" row, opened through its
        /// public link). Added by ReadyMadeSeeder, not from the app. Its
        /// dates only order the days: people see "Day 1", "Day 2".
        /// </summary>
        public bool IsReadyMade { get; set; }

        /// <summary>Ready-made trips: how many times people copied it into their own trips.</summary>
        public int ReadyMadeCopies { get; set; }

        /// <summary>
        /// Ready-made trips: photos, best time, pace, travel between stops and
        /// each day's title and photo, as JSON. See <see cref="TripIdea"/>.
        /// </summary>
        public string? IdeaJson { get; set; }

        public string Status
        {
            get
            {
                if (StartDate == null || EndDate == null)
                    return "draft";

                var today = DateTime.UtcNow.Date;

                if (EndDate.Value.Date < today)
                    return "completed";

                if (StartDate.Value.Date <= today && today <= EndDate.Value.Date)
                    return "in_progress";

                return "planning";
            }
        }

        // Navigation properties
        public User User { get; set; }
        public ICollection<TripDestination> Destinations { get; set; } = new List<TripDestination>();
        public ICollection<TripMember> Members { get; set; } = new List<TripMember>();
    }
}
