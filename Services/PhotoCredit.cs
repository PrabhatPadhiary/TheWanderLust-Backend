#nullable enable
using System.Net;
using System.Text.RegularExpressions;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>Who took a Google photo, from its html_attributions.</summary>
    public sealed record PhotoCredit(string Name, string? Url)
    {
        private static readonly Regex Link = new(
            @"<a\s[^>]*href=""(?<url>[^""]*)""[^>]*>(?<name>.*?)</a>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);

        public static PhotoCredit? From(IEnumerable<string>? attributions)
        {
            var html = attributions?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));
            if (html == null) return null;
            var link = Link.Match(html);
            var name = WebUtility.HtmlDecode(Tags.Replace(link.Success ? link.Groups["name"].Value : html, "")).Trim();
            if (name.Length == 0) return null;
            var url = link.Success ? WebUtility.HtmlDecode(link.Groups["url"].Value) : null;
            if (url?.StartsWith("//") == true) url = "https:" + url;
            return new PhotoCredit(name, url?.StartsWith("https://") == true ? url : null);
        }
    }
}
