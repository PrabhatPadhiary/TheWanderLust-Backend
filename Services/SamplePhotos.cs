namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Free stand-ins for Google place photos while testing locally
    /// (GooglePlaces:UseSamplePhotos), so testing costs no photo calls.
    /// </summary>
    public static class SamplePhotos
    {
        private static readonly int[] PexelsIds =
        {
            1032650, 417173, 466685, 2225442, 1450353, 247502,
            2166559, 1010657, 1440476, 2929906, 259447,
        };

        /// <summary>A sample picture's link: always the same one for the same key.</summary>
        public static string UrlFor(string key, int width)
        {
            // string.GetHashCode changes on every restart, so add it up by hand.
            uint hash = 17;
            foreach (var c in key) hash = unchecked(hash * 31 + c);

            var id = PexelsIds[hash % (uint)PexelsIds.Length];
            return $"https://images.pexels.com/photos/{id}/pexels-photo-{id}.jpeg?auto=compress&cs=tinysrgb&w={width}";
        }
    }
}
