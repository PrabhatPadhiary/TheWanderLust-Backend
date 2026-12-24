#nullable enable
using System.Security;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using TheWanderLustWebAPI.Context;

namespace TheWanderLustWebAPI.Controllers
{
    /// <summary>
    /// wayraa.com/sitemap-content.xml (the website forwards it here): the
    /// pages that come from the database, so search engines find new ones
    /// without the website being deployed again. For now the trip ideas
    /// (wayraa.com/trips/&lt;slug&gt;); community stories come next.
    /// The site's fixed pages are in the website's own sitemap.xml.
    /// </summary>
    [ApiController]
    public class SitemapController : ControllerBase
    {
        private readonly AppDbContext _dbContext;
        private readonly IMemoryCache _cache;
        private readonly IConfiguration _config;

        public SitemapController(AppDbContext dbContext, IMemoryCache cache, IConfiguration config)
        {
            _dbContext = dbContext;
            _cache = cache;
            _config = config;
        }

        [HttpGet("sitemap-content.xml")]
        [AllowAnonymous]
        public async Task<IActionResult> Get(CancellationToken ct)
        {
            var site = (_config["PublicLinks:SiteUrl"] ?? "https://wayraa.com").TrimEnd('/');
            var ideas = await PublicTripsController.TripIdeaLinksAsync(_dbContext, _cache, ct);

            var xml = new StringBuilder();
            xml.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            xml.AppendLine("<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">");
            void Url(string path, DateTime? changed, string freq, string priority)
            {
                xml.Append("  <url><loc>").Append(SecurityElement.Escape(site + path)).Append("</loc>");
                if (changed is DateTime d && d.Year > 2000) xml.Append("<lastmod>").Append(d.ToString("yyyy-MM-dd")).Append("</lastmod>");
                xml.Append("<changefreq>").Append(freq).Append("</changefreq><priority>").Append(priority).AppendLine("</priority></url>");
            }

            if (ideas.Count > 0) Url("/trips", ideas.Max(i => i.UpdatedAt), "weekly", "0.8");
            foreach (var idea in ideas) Url($"/trips/{idea.Slug}", idea.UpdatedAt, "monthly", "0.7");
            xml.AppendLine("</urlset>");

            Response.Headers.CacheControl = "public, max-age=3600";
            return Content(xml.ToString(), "application/xml; charset=utf-8");
        }
    }
}
