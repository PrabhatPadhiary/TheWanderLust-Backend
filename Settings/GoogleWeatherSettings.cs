namespace TheWanderLustWebAPI.Settings
{
    /// <summary>
    /// Google Weather API (its own key, restricted to Weather API only). On
    /// Render: GoogleWeather__ApiKey. Without a key, trips just get no weather.
    /// </summary>
    public class GoogleWeatherSettings
    {
        public string ApiKey { get; set; }
        public string BaseUrl { get; set; } = "https://weather.googleapis.com/v1";
    }
}
