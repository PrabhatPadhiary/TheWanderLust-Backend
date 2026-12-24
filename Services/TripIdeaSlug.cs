#nullable enable
using System.Globalization;
using System.Text;

namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// A trip idea's web address, made from its name: "Goa in 4 days" →
    /// "goa-in-4-days" (wayraa.com/trips/goa-in-4-days). Renaming an idea
    /// changes its address, so names are best left as they are once live.
    /// </summary>
    public static class TripIdeaSlug
    {
        public static string For(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            // Accents off ("Sikkim é" → "sikkim e"), then letters and digits only.
            var plain = name.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(plain.Length);
            var dash = false;
            foreach (var c in plain)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                if (c < 128 && char.IsLetterOrDigit(c))
                {
                    sb.Append(char.ToLowerInvariant(c));
                    dash = false;
                }
                else if (!dash && sb.Length > 0)
                {
                    sb.Append('-');
                    dash = true;
                }
            }
            var slug = sb.ToString().TrimEnd('-');
            return slug.Length > 80 ? slug[..80].TrimEnd('-') : slug;
        }
    }
}
