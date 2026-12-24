#nullable enable
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TheWanderLustWebAPI.Context;

namespace TheWanderLustWebAPI.Controllers
{
    /// <summary>
    /// wayraa.com/community/story/&lt;id&gt; itself (the website forwards it
    /// here): the website's page with the story already in it — title,
    /// description, photo, canonical link, Article data, and the story's text
    /// inside app-root — so search engines and link previews (WhatsApp) read
    /// it without running JavaScript. The website then starts and shows the
    /// story as usual, replacing that text.
    ///
    /// Only public, published stories by active accounts are indexed. Any
    /// other id (a draft, a private story, a suspended author, not found)
    /// gets the plain page, noindex, and the website takes it from there
    /// (the author can still open their own private story).
    /// </summary>
    [ApiController]
    public class StoryPagesController : ControllerBase
    {
        private readonly AppDbContext _dbContext;
        private readonly IHttpClientFactory _http;
        private readonly IMemoryCache _cache;
        private readonly IConfiguration _config;
        private readonly ILogger<StoryPagesController> _logger;

        public StoryPagesController(AppDbContext dbContext, IHttpClientFactory http, IMemoryCache cache,
            IConfiguration config, ILogger<StoryPagesController> logger)
        {
            _dbContext = dbContext;
            _http = http;
            _cache = cache;
            _config = config;
            _logger = logger;
        }

        private string SiteUrl => (_config["PublicLinks:SiteUrl"] ?? "https://wayraa.com").TrimEnd('/');

        [HttpGet("community/story/{id}")]
        [AllowAnonymous]
        public async Task<IActionResult> Page(string id, CancellationToken ct)
        {
            var shell = await PublicTripsController.LoadSiteShell(_http, _cache, SiteUrl, _logger, ct);
            if (shell == null)
                return StatusCode(503, "Wayraa is busy. Please try again in a minute.");

            // Not cached: a story made private stops showing at once.
            Response.Headers.CacheControl = "no-cache";

            var site = SiteUrl;
            var story = Guid.TryParse(id, out var storyId)
                ? await _dbContext.Journals.AsNoTracking()
                    .Where(j => j.Id == storyId && j.Status == "published" && j.Visibility == "public" && j.User.IsActive)
                    .Select(j => new
                    {
                        j.Id, j.Title, j.Body, j.Destination, j.Destinations, j.StartDate, j.EndDate,
                        j.TravelersCount, j.ProTips, j.PublishedAt, j.CreatedAt, j.UpdatedAt,
                        Author = j.User.Name,
                        Photos = j.Photos.OrderBy(p => p.Order).Select(p => new { p.Url, p.Caption }).ToList(),
                        Places = j.Places.Select(p => new { p.PlaceName, p.Category }).ToList(),
                    })
                    .FirstOrDefaultAsync(ct)
                : null;

            string html;
            if (story == null)
            {
                // The website shows "not found" (or the author's own private story).
                html = PublicTripsController.WithPreview(shell, "Travel story · Wayraa",
                    "Trip stories, itineraries, places and tips shared by real travellers on Wayraa.",
                    $"{site}/assets/images/og/wayraa-og.jpg", $"{site}/community/story/{WebUtility.UrlEncode(id)}");
            }
            else
            {
                var url = $"{site}/community/story/{story.Id}";
                var text = Squash(story.Body);
                var description = text.Length > 155 ? CutAtWord(text, 152) + "…" : text;
                if (description.Length == 0) description = $"A trip to {story.Destination}, shared on Wayraa.";
                var photo = story.Photos.FirstOrDefault()?.Url;
                var title = $"{story.Title} · {story.Destination} travel story · Wayraa";

                // The same Article the website adds once it runs.
                var jsonLd = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["@context"] = "https://schema.org",
                    ["@type"] = "Article",
                    ["headline"] = story.Title,
                    ["description"] = description,
                    ["image"] = photo != null ? new[] { photo } : null,
                    ["datePublished"] = story.PublishedAt ?? story.CreatedAt,
                    ["dateModified"] = story.UpdatedAt,
                    ["author"] = new Dictionary<string, object?> { ["@type"] = "Person", ["name"] = story.Author ?? "Wayraa traveller" },
                    ["publisher"] = new Dictionary<string, object?>
                    {
                        ["@type"] = "Organization",
                        ["name"] = "Wayraa",
                        ["logo"] = new Dictionary<string, object?> { ["@type"] = "ImageObject", ["url"] = $"{site}/assets/images/logo/wayraa_logo_notext.png" },
                    },
                    ["mainEntityOfPage"] = url,
                    ["contentLocation"] = new Dictionary<string, object?> { ["@type"] = "Place", ["name"] = story.Destination },
                }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
                // "</" can't end the script early.
                var head = $"<script type=\"application/ld+json\" id=\"page-jsonld\">{jsonLd.Replace("</", "<\\/")}</script>";

                html = PublicTripsController.WithPreview(shell, title, description,
                    photo ?? $"{site}/assets/images/og/wayraa-og.jpg", url,
                    index: true, type: "article", head: head,
                    body: Article(story.Title, story.Author, story.Destination, story.Destinations, story.StartDate, story.EndDate,
                        story.Body, story.ProTips, story.Photos.Select(p => (p.Url, p.Caption)).ToList(),
                        story.Places.Select(p => p.PlaceName).ToList()));
            }

            return Content(html, "text/html; charset=utf-8");
        }

        /// <summary>
        /// The story as plain HTML, readable for the moment before the website
        /// starts (it then draws its own page in its place).
        /// </summary>
        private static string Article(string title, string? author, string destination, List<string>? destinations,
            DateTime? start, DateTime? end, string? body, string? tips, List<(string Url, string? Caption)> photos, List<string> places)
        {
            string E(string? s) => WebUtility.HtmlEncode(s ?? "");
            var sb = new StringBuilder();
            sb.Append("<article style=\"max-width:720px;margin:0 auto;padding:110px 20px 48px;font-family:Poppins,system-ui,sans-serif;color:#1C2833;line-height:1.65\">");
            sb.Append("<p style=\"margin:0 0 8px;font-size:.75rem;font-weight:700;letter-spacing:.2em;text-transform:uppercase;color:#A8360F\"><a href=\"/community\" style=\"color:inherit;text-decoration:none\">Community</a> · ")
              .Append(E(destination)).Append("</p>");
            sb.Append("<h1 style=\"margin:0 0 10px;font-family:'Playfair Display',Georgia,serif;font-size:2.4rem;line-height:1.1\">").Append(E(title)).Append("</h1>");
            var facts = new List<string>();
            if (!string.IsNullOrWhiteSpace(author)) facts.Add($"By {E(author)}");
            if (start != null) facts.Add(E(end != null && end.Value.Date != start.Value.Date
                ? $"{start:d MMM} – {end:d MMM yyyy}" : $"{start:d MMM yyyy}"));
            if (destinations is { Count: > 1 }) facts.Add(E(string.Join(" → ", destinations)));
            if (facts.Count > 0) sb.Append("<p style=\"margin:0 0 22px;color:#4F6070\">").Append(string.Join(" · ", facts)).Append("</p>");
            if (photos.Count > 0)
                sb.Append("<img src=\"").Append(E(photos[0].Url)).Append("\" alt=\"").Append(E(photos[0].Caption ?? title))
                  .Append("\" style=\"width:100%;aspect-ratio:4/3;object-fit:cover;border-radius:16px;background:#EEF2F4\">");
            foreach (var para in Paragraphs(body))
                sb.Append("<p>").Append(E(para)).Append("</p>");
            if (!string.IsNullOrWhiteSpace(tips))
            {
                sb.Append("<h2 style=\"font-size:1.2rem;margin:28px 0 8px\">Tips</h2>");
                foreach (var para in Paragraphs(tips)) sb.Append("<p>").Append(E(para)).Append("</p>");
            }
            if (places.Count > 0)
            {
                sb.Append("<h2 style=\"font-size:1.2rem;margin:28px 0 8px\">Places in this story</h2><ul>");
                foreach (var place in places.Distinct().Take(40)) sb.Append("<li>").Append(E(place)).Append("</li>");
                sb.Append("</ul>");
            }
            // The rest of the photos (lazy: only if someone scrolls before the app starts).
            foreach (var (url, caption) in photos.Skip(1).Take(11))
                sb.Append("<img src=\"").Append(E(url)).Append("\" alt=\"").Append(E(caption ?? title))
                  .Append("\" loading=\"lazy\" style=\"width:100%;margin-top:12px;border-radius:16px\">");
            sb.Append("<p style=\"margin-top:32px\"><a href=\"/community\" style=\"color:#A8360F;font-weight:600\">More travel stories on Wayraa</a></p>");
            sb.Append("</article>");
            return sb.ToString();
        }

        private static IEnumerable<string> Paragraphs(string? text) =>
            (text ?? "").Replace("\r\n", "\n").Split('\n')
                .Select(p => p.Trim()).Where(p => p.Length > 0);

        private static string Squash(string? text) =>
            System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();

        private static string CutAtWord(string text, int max)
        {
            var cut = text[..max];
            var space = cut.LastIndexOf(' ');
            return space > max / 2 ? cut[..space] : cut;
        }
    }
}
