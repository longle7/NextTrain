using System.IO.Compression;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using NextTrain.Api.Controllers;
using NextTrain.Api.Data;
using NextTrain.Api.Services;
using NextTrain.Core.Services;
using Polly;

// NextTrain API: the entry point. It runs top to bottom once, when the API starts.
//
//   1. Register services ("dependency injection"): everything a controller asks for in its constructor or with
//      [FromServices] is set up here: the database, the MBTA client and its cache, station import and lookup,
//      and the background station refresh.
//   2. Build the app, apply database migrations, and set up the middleware pipeline. Middleware runs in the
//      order it's added, for every request.
//   3. app.Run() starts listening for HTTP requests.
//
// How one request flows, e.g. GET /stations/place-pktrm/predictions:
//   forwarded IP -> compression -> error handling -> CORS -> rate limit -> routing -> StationsController.GetPredictions
//     -> StationLookupService reads the station from memory, or SQL Server once every 10 minutes
//     -> IMbtaClient returns the cached departures, or fetches them from MBTA and caches them for 15 seconds
//   -> the controller's return value is serialized to JSON. If MBTA fails, MbtaUnavailableFilter answers 503.
// See docs/backend.md for the bigger picture.

var builder = WebApplication.CreateBuilder(args);

// ---- 1. Services -------------------------------------------------------------------------------------------

// Database: EF Core over SQLite, one file. One NextTrainDbContext per request ("scoped").
// In production the file sits on an Azure Files share mounted at /data (appsettings.Production.json), so it outlives
// deploys; that replaced Azure SQL, which was over half the bill. One writer only, like the API itself (one replica).
// ponytail: the share is mounted with nobrl (SQLite's locks fail over SMB), so nothing stops two replicas writing at once;
// a deploy overlaps old and new for seconds, and writes are rare. Move to a database server if writes or replicas grow.
builder.Services.AddDbContext<NextTrainDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Sqlite")));

// MBTA client: an HttpClient that gives up after 10 seconds and retries brief failures (5xx, 408, network)
// twice with a short backoff. 429 "too many requests" isn't retried: the in-memory cache keeps us under the limit.
builder.Services.AddMemoryCache();
// Asks for gzip/brotli: MBTA's JSON is 5-14x smaller on the wire. One handler for the app's life, instead of a new one
// (and new TCP and TLS handshakes with MBTA) every 2 minutes; its connections are renewed every 5 minutes so DNS
// changes still apply.
builder.Services.AddHttpClient<IMbtaClient, MbtaClient>(client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
    .AddTransientHttpErrorPolicy(policy =>
        policy.WaitAndRetryAsync(2, attempt => TimeSpan.FromMilliseconds(300 * attempt)));

// Stations: importing them from MBTA into the database, and reading them back.
builder.Services.AddScoped<IStationImportService, StationImportService>();
builder.Services.AddScoped<StationLookupService>();

// A background job that imports stations at startup and daily (Stations:RefreshHours), so production is never empty.
builder.Services.AddHostedService<StationRefreshService>();

// The clock, injected so tests can fix the time (ConnectionsController).
builder.Services.AddSingleton(TimeProvider.System);

// Delay notifications: every minute, major alerts on riders' commutes go to their phones through Apple's push service
// (DelayNotifier). Off until the APNs key is configured (Apns:KeyId, Apns:PrivateKey). One sender for the whole app,
// so it reuses its Apple token and connection as Apple asks. The connection is kept 10 minutes idle: the default 1 minute
// would close it just before each round, which comes every minute, and pay a new TLS handshake each time.
builder.Services.AddSingleton<IApnsSender>(services => new ApnsSender(
    new HttpClient(new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10) }) { Timeout = TimeSpan.FromSeconds(10) },
    services.GetRequiredService<IConfiguration>(),
    services.GetRequiredService<ILogger<ApnsSender>>()));
builder.Services.AddHostedService<DelayNotifier>();
// Live Activities keep counting down with the app closed: every minute, fresh times for each one (LiveActivityUpdater).
builder.Services.AddHostedService<LiveActivityUpdater>();

// Controllers handle the HTTP endpoints. MbtaUnavailableFilter turns "MBTA is down" into a 503 for all of them.
builder.Services.AddControllers(options => options.Filters.Add<MbtaUnavailableFilter>());

// The iPhone app runs the web app from capacitor://localhost and calls this API cross-origin.
// Allowed origins come from configuration (Cors:AllowedOrigins); the web app itself is same-origin and needs none.
// The app's requests carry X-User-Id, so the browser asks first (a preflight OPTIONS). Without a max age it remembers
// the answer 5 seconds, less than the 10-second polls: every request would be two. 10 minutes is Safari's longest.
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins(builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
    .AllowAnyHeader()
    .AllowAnyMethod()
    .SetPreflightMaxAge(TimeSpan.FromMinutes(10))));

// GET /health for the host's health probe: 200 when the database is reachable, 503 when not.
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");

// Every error is problem JSON (the app shows its "title" or first "errors" entry): unhandled exceptions become a
// 500 without internals, and bare status codes like 404 get a body.
builder.Services.AddProblemDetails();

// Compress responses: the map polls /vehicles every 10 seconds and the station and shape lists are tens of KB,
// all over mobile data. Safe over HTTPS: no response carries a secret for a BREACH-style attack to extract.
// "Optimal" (Brotli quality 4) instead of the default "Fastest": the bus stop list shrinks from 213 KB to about
// 140 KB for a few milliseconds of work, and small responses barely notice.
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Optimal);
builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Optimal);

// The client's real IP. Each proxy in front of the API appends the address it saw to X-Forwarded-For, so with
// Proxy:Hops proxies the client is that many entries from the end, and anything a client wrote before it is ignored.
//   1 (default): only Azure's ingress, which appends the client.
//   2: Cloudflare, then Azure's ingress ("client, cloudflare"). Only safe once the ingress accepts Cloudflare's IPs
//      alone; otherwise a client could skip Cloudflare and pick the IP it's counted as.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
    options.ForwardLimit = builder.Configuration.GetValue("Proxy:Hops", 1);
    options.KnownIPNetworks.Clear(); // the proxies' addresses aren't fixed
    options.KnownProxies.Clear();
});

// Don't advertise the web server ("server: Kestrel") to scanners.
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

// Rate limit per client IP (RateLimit:PerMinute): one misbehaving client or script can't run up the hosting bill or
// use up the MBTA key's quota for everyone. The app makes about 20 requests a minute, so the default leaves room for
// many people behind one address (an office, a phone carrier). /health is exempt so the host's probe never fails.
// ponytail: fixed window per IPv6 address, not per /64; limit by prefix if someone rotates addresses to get around it.
var perMinute = builder.Configuration.GetValue("RateLimit:PerMinute", 600);
builder.Services.AddRateLimiter(options =>
{
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        context.Request.Path.StartsWithSegments("/health")
            ? RateLimitPartition.GetNoLimiter("health")
            : RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));
    // Error reports (POST /client-errors): a few per device is plenty, and a flood would only bury real ones.
    options.AddPolicy("client-errors", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    // Trip plans (GET /trips): each costs up to 24 MBTA calls, and the app asks twice a minute. Without this, one
    // script could use up the MBTA key's 1,000 calls a minute that every rider shares.
    options.AddPolicy("trips", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    options.OnRejected = async (rejected, _) =>
    {
        if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            rejected.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        await Results.Problem(title: "Too many requests. Wait a minute and try again.", statusCode: StatusCodes.Status429TooManyRequests)
            .ExecuteAsync(rejected.HttpContext);
    };
});

// Swagger: interactive API docs at /swagger (Development only, see below). Not registered elsewhere, so production
// starts a little faster when it wakes from zero.
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();
}

var app = builder.Build();

// ---- 2. Startup checks and the middleware pipeline ----------------------------------------------------------

// Without a key MBTA allows 20 requests a minute, shared by every user: fine for development, not for release.
if (!app.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(app.Configuration["Mbta:ApiKey"]))
{
    app.Logger.LogWarning("No MBTA API key (Mbta:ApiKey): MBTA allows only 20 requests a minute without one. Get a free key at https://api-v3.mbta.com.");
}

app.UseForwardedHeaders();

// A third of production requests are 404s, in bursts at commute times: likely a client asking for something gone, and
// each burst outside a commute window wakes the API. Log which route answered 404 so the cause can be found: the route
// template ("api/commutes/{id}"), never the IDs in it, the IP or the user. A path no route matched is logged by its
// first segment only, which is enough to tell scanners ("wp-login.php") from an app calling a removed path.
app.Use(async (context, next) =>
{
    await next();
    if (context.Response.StatusCode != StatusCodes.Status404NotFound) return;
    var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
    var where = route ?? "no route: /" + FirstSegment(context.Request.Path);
    app.Logger.LogWarning("404 from {Route} ({Method})", where, context.Request.Method);
});
app.UseResponseCompression();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler(); // Development keeps the detailed error page
}
app.UseStatusCodePages();

// Apply pending migrations so a fresh database (e.g., in Docker) gets its schema.
// ponytail: migrate on startup, move to a deploy step if multiple instances run at once.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<NextTrainDbContext>().Database;
    // Only when there's something to apply: Migrate first takes EF's lock, on SQLite a row that only Migrate deletes and
    // that EF waits on forever, so a start killed while holding it (a crash-looping deploy) left every later start stuck
    // until someone deleted the row. A start killed while applying a migration still would; those deploys are rare.
    if (db.GetPendingMigrations().Any()) db.Migrate();
    // EF creates SQLite files in WAL mode, which needs memory shared between processes on one machine: over the Azure
    // Files share, a new revision couldn't open the file while the old one still had it, so every deploy crash-looped
    // until the nightly scale to zero. The rollback journal works over SMB. The mode is stored in the file, so this
    // switches the production file once (the first start with no other replica running) and is a no-op after.
    db.ExecuteSqlRaw("PRAGMA journal_mode = DELETE;");
}

// Development only: Swagger, and a manual station import (not mapped at all in other environments).
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();

    // POST /admin/import-stations
    app.MapPost("/admin/import-stations", async (IStationImportService importer) =>
    {
        await importer.ImportStationsAsync();
        return Results.Ok("Stations imported.");
    });
}

app.UseCors(); // before the limiter, so a 429 carries CORS headers and the app can show its message
app.UseRateLimiter();
app.MapHealthChecks("/health");
app.MapControllers(); // every [ApiController] class in Controllers/ becomes a set of endpoints

// ---- 3. Go -------------------------------------------------------------------------------------------------
app.Run();

// "/wp-login.php/x?y" -> "wp-login.php": letters, digits and .-_ only, at most 40, so nothing a rider typed gets logged.
static string FirstSegment(PathString path) =>
    new string((path.Value ?? "").TrimStart('/').Split('/')[0].Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_').Take(40).ToArray());
