using System.Reflection;
using Microsoft.AspNetCore.HttpLogging;
using GC.Infrastructure;
using Npgsql;
using GC.Web;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "dist")
});

// Optional private local configuration. Environment/command-line settings still win.
var privateSettings = Environment.GetEnvironmentVariable("GC_WEB_CONFIG_PATH");
PrivateWebSettings.Load(builder.Configuration, builder.Environment.EnvironmentName, privateSettings);
builder.Configuration.AddEnvironmentVariables().AddCommandLine(args);
if ((!ulong.TryParse(builder.Configuration["Discord:GuildId"], out var guildId) || guildId == 0) &&
    ulong.TryParse(builder.Configuration["Deployment:DiscordGuildId"], out var deploymentGuild) && deploymentGuild != 0)
    builder.Configuration["Discord:GuildId"] = deploymentGuild.ToString(System.Globalization.CultureInfo.InvariantCulture);

// Older server environments use the original PATREON_* names. Canonical settings take precedence.
foreach (var (name, alias) in new[] { ("ClientId", "PATREON_ID"), ("ClientSecret", "PATREON_SECRET"),
    ("CreatorAccessToken", "PATREON_ACCESS_TOKEN") })
{
    var key = $"Patreon:{name}";
    if (string.IsNullOrWhiteSpace(builder.Configuration[key]) && !string.IsNullOrWhiteSpace(builder.Configuration[alias]))
        builder.Configuration[key] = builder.Configuration[alias];
}

builder.Services.AddMemoryCache();
builder.Services.AddSingleton<PlayerLeaderboard>();
builder.Services.AddSingleton(new ServerModBandwidth(builder.Configuration));
builder.Services.AddSingleton(new GameMissionCatalog(Integrations.GameServer(builder.Configuration) == MissionLaunchQueue.LocalLobby, TimeProvider.System));
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
builder.Services.AddSingleton<CatalogBrowseCache>();
builder.Services.AddHostedService(services => services.GetRequiredService<CatalogBrowseCache>());
builder.Services.AddSingleton<MissionMods>();
builder.Services.AddHostedService(services => services.GetRequiredService<MissionMods>());
builder.Services.AddSingleton(services => ServerModDownloads.CreateCatalog(services.GetRequiredService<IConfiguration>(),
    services.GetRequiredService<ILogger<ServerModCatalog>>()));
builder.Services.AddSingleton<MissionInventory>();
builder.Services.AddHostedService(services => services.GetRequiredService<MissionInventory>());
builder.Services.AddHttpClient("reforger-workshop", client =>
{
    client.BaseAddress = new Uri("https://reforger.armaplatform.com/workshop/");
    client.Timeout = TimeSpan.FromSeconds(12);
    client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
});

var connectionString = builder.Configuration.GetConnectionString("Gc");
bool provision = args.Contains("--setup-database", StringComparer.Ordinal);
if (provision || args.Contains("--migrate", StringComparer.Ordinal))
{
    if (string.IsNullOrWhiteSpace(connectionString)) throw new InvalidOperationException("ConnectionStrings__Gc is required for migrations.");
    if (provision)
    {
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        var name = target.Database;
        if (string.IsNullOrWhiteSpace(name) || name is "postgres" or "template0" or "template1" || System.Text.Encoding.UTF8.GetByteCount(name)>63)
            throw new ArgumentException("Set Database to the dedicated website database name.");
        target.Database = "postgres";
        await using var maintenance = Database.Open(target.ConnectionString);
        await using var session = await OpenSetupConnection(maintenance);
        await using var check = new NpgsqlCommand("SELECT EXISTS (SELECT FROM pg_database WHERE datname=$1)",session);
        check.Parameters.AddWithValue(name);
        if (!Equals(await check.ExecuteScalarAsync(),true))
        {
            using var identifiers = new NpgsqlCommandBuilder();
            await using var create = new NpgsqlCommand("CREATE DATABASE " + identifiers.QuoteIdentifier(name),session);
            try { await create.ExecuteNonQueryAsync(); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateDatabase) { }
        }
    }
    await using var migrationSource = Database.Open(connectionString);
    await Database.Migrate(migrationSource);
    Console.WriteLine("Database migrations applied.");
    return;
}
if (Array.IndexOf(args,"--import-local-mission") is var importAt && importAt >= 0)
{
    if(importAt+1>=args.Length || string.IsNullOrWhiteSpace(connectionString))throw new ArgumentException("A mission manifest and database connection are required.");
    await using var db=Database.Open(connectionString);
    var manifest=await File.ReadAllTextAsync(args[importAt+1]);
    if(Array.IndexOf(args,"--mission-header") is var headerAt && headerAt>=0)
    {
        if(headerAt+1>=args.Length)throw new ArgumentException("A mission header path is required.");
        if(args.Contains("--mission-content"))throw new ArgumentException("Generated content now belongs in the mission header. Refresh it in Workbench and omit --mission-content.");
        manifest=await LocalMissionImport.WithHeaderFile(manifest,args[headerAt+1]);
    }
    var id=await LocalMissionImport.Import(db,manifest,args.Contains("--replace-mission-list"));
    Console.WriteLine("Imported mission: "+id);return;
}
if (!string.IsNullOrWhiteSpace(connectionString))
{
    builder.Services.AddSingleton(_ => Database.Open(connectionString));
    builder.Services.AddHostedService<ServerModTraffic>();
    builder.Services.AddHostedService<MissionAarPosts>();
    builder.Services.AddSingleton<AarReplayPosts>();
    builder.Services.AddHostedService(sp=>sp.GetRequiredService<AarReplayPosts>());
    builder.Services.AddHostedService<AdminActionFeed>();
    builder.Services.AddSingleton<GameWarnings>();
    builder.Services.AddHostedService(sp=>sp.GetRequiredService<GameWarnings>());
    static void ConfigureDiscord(HttpClient client)
    {
        client.BaseAddress = new Uri("https://discord.com/api/v10/");
        client.Timeout = TimeSpan.FromSeconds(8);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordBot (https://new.globalconflicts.net, 1.0)");
    }
    builder.Services.AddHttpClient("discord-aar", ConfigureDiscord)
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddHttpClient("discord-media", ConfigureDiscord).RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    MediaRoutes.Configure(builder.Services);
    // Discord includes the webhook secret in the request path.
    builder.Services.AddHttpClient("game-chat-webhook", ConfigureDiscord).RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
}
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<WebsitePageErrors>();
Identity.Configure(builder);
SiteOperations.Configure(builder);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddConcurrencyLimiter("player-stats", limiter => { limiter.PermitLimit = 5; limiter.QueueLimit = 12; });
    options.AddConcurrencyLimiter("intake", limiter => { limiter.PermitLimit = 2; limiter.QueueLimit = 0; });
    options.AddConcurrencyLimiter("admin-workspace", limiter => { limiter.PermitLimit = 5; limiter.QueueLimit = 4; });
    options.AddConcurrencyLimiter("game-admin", limiter => { limiter.PermitLimit = 2; limiter.QueueLimit = 0; });
    options.AddConcurrencyLimiter("game-admin-changes", limiter => { limiter.PermitLimit = 8; limiter.QueueLimit = 0; });
    options.AddConcurrencyLimiter("game-reviews", limiter => { limiter.PermitLimit = 8; limiter.QueueLimit = 128; });
});

builder.Services.AddHttpLogging(options =>
{
    options.LoggingFields = HttpLoggingFields.RequestMethod
        | HttpLoggingFields.RequestPath
        | HttpLoggingFields.ResponseStatusCode
        | HttpLoggingFields.Duration;
    options.CombineLogs = true;
});

var app = builder.Build();
app.UseExceptionHandler();
WebsitePageErrors.UseMaintenancePages(app);
app.UseStatusCodePages(async status =>
{
    var http = status.HttpContext;
    if (!WebsitePageErrors.IsDocument(http)) return;
    http.Response.Headers.CacheControl = "no-store";
    await WebsitePageErrors.Page(http.Response.StatusCode).ExecuteAsync(http);
});
app.UseHttpLogging();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/diagnostics") || context.Request.Path.StartsWithSegments("/auth") || context.Request.Path.StartsWithSegments("/api/auth") ||
        context.Request.Path.StartsWithSegments("/api/me") || context.Request.Path.StartsWithSegments("/api/admin") ||
        context.Request.Path.StartsWithSegments("/admin") || context.Request.Path.StartsWithSegments("/playback") ||
        context.Request.Path == "/account.html" || context.Request.Path == "/login" || context.Request.Path == "/insufficient-permissions")
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Frame-Options"] = "DENY";
    }
    // Replay links from earlier releases used the general admin page.
    if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/admin" && context.Request.Query.ContainsKey("world"))
    {
        context.Response.Redirect(context.Request.PathBase + "/admin/maps" + context.Request.QueryString);
        return;
    }
    // Page URLs and shared asset URLs persist across releases. Revalidate their
    // cached copies together so navigation always uses the current site layout.
    context.Response.OnStarting(() =>
    {
        var response = context.Response;
        if (!response.Headers.ContainsKey("Cache-Control") && response.ContentType is string type &&
            (type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
             type.StartsWith("text/css", StringComparison.OrdinalIgnoreCase) ||
             type.StartsWith("text/javascript", StringComparison.OrdinalIgnoreCase) ||
             type.StartsWith("application/javascript", StringComparison.OrdinalIgnoreCase)))
            response.Headers.CacheControl = "no-cache";
        return Task.CompletedTask;
    });
    await next(context);
});
app.UseAuthentication();
app.UseAuthorization();
// Compress only public data and static assets. Never mix reflected input or
// account data into compressed HTTPS responses.
app.UseWhen(context => HttpMethods.IsGet(context.Request.Method) && context.Request.Path.Value is {} path &&
    (path is "/missions" or "/api/catalog/browse" or "/api/catalog/installations" or "/api/catalog/archive" or "/api/catalog/maps" or "/aar" ||
     context.GetEndpoint()?.Metadata.GetMetadata<PlaybackRoutes.PublicBatch>() is not null ||
     (path.StartsWith("/api/catalog/",StringComparison.Ordinal) && Guid.TryParseExact(path.AsSpan(13),"D",out _)) ||
     (context.GetEndpoint() is null && Path.GetExtension(path) is ".js" or ".mjs" or ".css" or ".svg" or ".json")),
    branch => branch.UseResponseCompression());
var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
var revision = version?.Split('+').Last();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = file =>
    {
        // Old tabs can request a previous revision after a switch. Never cache
        // today's bytes indefinitely under yesterday's URL.
        if (revision?.Length==40 && Path.GetExtension(file.File.Name) is ".js" or ".mjs" or ".css" &&
            file.Context.Request.Query["rev"]==revision)
            file.Context.Response.Headers.CacheControl="public, max-age=31536000, immutable";
    }
});
Identity.Map(app);
CommunityEvents.Map(app);
AdminData.Map(app);
Diagnostics.Map(app);
SiteOperations.Map(app);
MapPackages.Map(app);
ServerModDownloads.Map(app,ManualDownloads.Public);
Integrations.Map(app);
CatalogRoutes.Map(app);
MediaRoutes.Map(app);

// Liveness only: database and external services are not part of this slice.
var instance = Guid.NewGuid();
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", version, instance }));
app.MapGet("/api/ready", async (HttpContext context) =>
{
    var database = context.RequestServices.GetService<NpgsqlDataSource>();
    if (database is null) return Results.Json(new { status = "not_configured" }, statusCode: 503);
    try
    {
        return await Database.IsReady(database, context.RequestAborted)
            ? Results.Ok(new { status = "ready" })
            : Results.Json(new { status = "schema_mismatch" }, statusCode: 503);
    }
    catch (Exception error) when (error is NpgsqlException or TimeoutException)
    {
        return Results.Json(new { status = "unavailable" }, statusCode: 503);
    }
});

app.Run();

static async Task<NpgsqlConnection> OpenSetupConnection(NpgsqlDataSource database)
{
    for (var attempt = 1; ; attempt++)
    {
        try { return await database.OpenConnectionAsync(); }
        catch (NpgsqlException ex) when (attempt < 3 && ex.InnerException is IOException)
        {
            Console.Error.WriteLine($"Database connection interrupted before setup (attempt {attempt}/3). Retrying...");
            await Task.Delay(TimeSpan.FromSeconds(attempt));
        }
    }
}
