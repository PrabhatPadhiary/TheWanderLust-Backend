using System.Threading.RateLimiting;
using FirebaseAdmin;
using Google.Apis.Auth.OAuth2;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using TheWanderLustWebAPI.Auth;
using TheWanderLustWebAPI.Context;
using TheWanderLustWebAPI.Live;
using TheWanderLustWebAPI.Services;
using TheWanderLustWebAPI.Settings;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    EnvironmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production"
});

// Disable file watching to avoid inotify limit issues on shared hosting
builder.Configuration.Sources
    .OfType<Microsoft.Extensions.Configuration.FileConfigurationSource>()
    .ToList()
    .ForEach(s => s.ReloadOnChange = false);

// Initialize Firebase Admin SDK
var firebaseCredentialPath = File.Exists("/etc/secrets/firebase-service-account.json")
    ? "/etc/secrets/firebase-service-account.json"
    : "wanderlust-35cd9-firebase-adminsdk-fbsvc-0e93d55526.json";

FirebaseApp.Create(new AppOptions
{
    Credential = GoogleCredential.FromFile(firebaseCredentialPath)
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.AddAuthentication("Firebase")
    .AddScheme<AuthenticationSchemeOptions, FirebaseAuthHandler>("Firebase", null);
builder.Services.AddAuthorization();

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("SqlServerConnStr")
    ));

builder.Services.Configure<GooglePlacesSettings>(
    builder.Configuration.GetSection("GooglePlaces"));
builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();
// Google Places API (New): the one client every Places call goes through.
builder.Services.AddHttpClient(GooglePlacesClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<GooglePlacesClient>();
builder.Services.AddTransient<IGooglePlacesService, GooglePlacesService>();
// Weather on the itinerary's day card: cached, few calls (see WeatherService).
builder.Services.Configure<GoogleWeatherSettings>(builder.Configuration.GetSection("GoogleWeather"));
builder.Services.AddHttpClient<WeatherService>(c => c.Timeout = TimeSpan.FromSeconds(10));
// Place id -> main photo, never stored (see PlacePhotoService).
builder.Services.AddSingleton<PlacePhotoService>();

// Viator tours and tickets (affiliate): see ViatorService.
builder.Services.Configure<ViatorSettings>(builder.Configuration.GetSection("Viator"));
builder.Services.AddHttpClient<ViatorService>();
// Loads its destinations list at start, so the first Home after a restart is quick.
builder.Services.AddHostedService<ViatorWarmUp>();

builder.Services.Configure<CloudinarySettings>(
    builder.Configuration.GetSection("Cloudinary"));
builder.Services.AddSingleton<CloudinaryService>();

// Push notifications (Expo push service): phones register their token, trip
// changes are queued by TripNotifier and sent grouped by the background worker.
builder.Services.AddHttpClient<PushService>(c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<NotificationQueueSignal>();
builder.Services.AddScoped<TripNotifier>();
builder.Services.AddScoped<StoryNotifier>();
builder.Services.AddScoped<ModerationService>();
builder.Services.AddScoped<NotificationSender>();
builder.Services.AddHostedService<NotificationDigestWorker>();
// Checklist reminders ("Due tomorrow: ..."), sent the evening before.
builder.Services.AddSingleton<ChecklistReminderSignal>();
builder.Services.AddHostedService<ChecklistReminderWorker>();
// "How was your trip? Share your story", the day after a trip ends.
builder.Services.AddHostedService<StoryPromptWorker>();
// Wayraa's ready-made trips (Data/ready-made-trips.json): added once, at start.
builder.Services.AddHostedService<ReadyMadeSeeder>();
// Saved coordinates: refreshed when opened, deleted after Google's 30 days.
// (Not while developing: the local API uses the live database.)
builder.Services.AddScoped<PlaceCoordinates>();
if (!builder.Environment.IsDevelopment())
    builder.Services.AddHostedService<CoordinateExpiryWorker>();

builder.Services.AddControllers(options =>
{
    // Live updates for the trip screen: broadcasts each trip change to its viewers.
    options.Filters.Add<TripLiveUpdatesFilter>();
});
builder.Services.AddSignalR();
builder.Services.AddSingleton<TripPresence>(); // who has each trip open (live "is here too")
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend",
        policy =>
        {
            policy.WithOrigins("http://localhost:4200", "http://localhost:8081", "http://192.168.1.2:8081", "exp://192.168.1.2:8081", "https://thewanderlust-frontend.onrender.com","https://wayraa.com","https://www.wayraa.com")
                  .AllowAnyHeader()
                  .AllowAnyMethod();
        });
});

// ── Rate limits for the endpoints that call Google (paid per request) ──────
// Per client IP, fixed one-minute windows. Real users stay far below these;
// a script hammering the API gets 429s instead of spending the Places quota.
//  - "google": place search / nearby / lists / details
//  - "photos": place photos (a screen can show dozens at once)
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        // Plain text, so the app shows it as the error message.
        context.HttpContext.Response.ContentType = "text/plain";
        await context.HttpContext.Response.WriteAsync("You're doing that too fast. Please wait a minute and try again.", token);
    };

    static string ClientKey(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    options.AddPolicy(RateLimits.Google, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    // Per account: the Firebase uid once signed in (so set after authentication).
    static string UserKey(HttpContext ctx) =>
        ctx.User.FindFirst("firebase_uid")?.Value is { Length: > 0 } uid ? "u:" + uid : "ip:" + ClientKey(ctx);

    void PerUser(Microsoft.AspNetCore.RateLimiting.RateLimiterOptions o, string name, int perMinute) =>
        o.AddPolicy(name, ctx => RateLimitPartition.GetFixedWindowLimiter(UserKey(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = perMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    PerUser(options, RateLimits.Comments, 10);
    PerUser(options, RateLimits.Likes, 60);
    PerUser(options, RateLimits.Safety, 20);
    PerUser(options, RateLimits.Uploads, 30);

    options.AddPolicy(RateLimits.Partners, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    options.AddPolicy(RateLimits.Photos, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 300,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));
});

// Behind Render's proxy every request comes from the proxy's address; take the
// real client IP from X-Forwarded-For (only the last hop, which the proxy adds,
// so a client can't fake its IP by sending its own header).
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

var app = builder.Build();

// First, so everything after sees the real client IP and scheme.
app.UseForwardedHeaders();

// Google photo links in any JSON response become links to our photo proxy,
// so the Google API key never leaves the server (see PlacePhotoLinks).
app.UseMiddleware<TheWanderLustWebAPI.Middleware.PhotoLinkRewriteMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Skip HTTPS redirection in Development so the mobile app (Expo Go on a phone)
// can reach the API over plain http://<LAN-IP>:5273 without being bounced to a
// self-signed HTTPS endpoint it can't validate.
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseCors("AllowFrontend");

app.UseAuthentication();
// Suspended accounts stop here (see SuspendedAccountMiddleware).
app.UseMiddleware<TheWanderLustWebAPI.Middleware.SuspendedAccountMiddleware>();
// After authentication: the per-account limits key on who's signed in.
app.UseRateLimiter();
app.UseAuthorization();

app.MapControllers();
app.MapHub<TripHub>(TripHub.Path);

app.Run();
