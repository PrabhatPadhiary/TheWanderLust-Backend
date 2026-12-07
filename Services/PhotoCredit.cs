#nullable enable

namespace TheWanderLustWebAPI.Services
{
    /// <summary>Who took a Google photo.</summary>
    public sealed record PhotoCredit(string Name, string? Url)
    {
        /// <summary>From a Places API (New) photo's authorAttributions.</summary>
        public static PhotoCredit? FromAuthors(IEnumerable<AuthorAttribution>? authors)
        {
            var author = authors?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.DisplayName));
            if (author == null) return null;
            return new PhotoCredit(author.DisplayName!.Trim(), SafeUrl(author.Uri));
        }

        /// <summary>An https link, also from Google's "//host/..." form; null otherwise.</summary>
        public static string? SafeUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            url = url.Trim();
            if (url.StartsWith("//")) url = "https:" + url;
            return url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : null;
        }
    }
}
