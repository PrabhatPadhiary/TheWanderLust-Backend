namespace TheWanderLustWebAPI.Settings
{
    public class GooglePlacesSettings
    {
        public string ApiKey { get; set; }

        /// <summary>
        /// For local testing: photos come back as free sample pictures and Google
        /// isn't called for them. Only takes effect in Development.
        /// </summary>
        public bool UseSamplePhotos { get; set; }
    }
}
