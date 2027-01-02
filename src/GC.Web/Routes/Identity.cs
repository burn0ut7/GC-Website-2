using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;
using System.Security.Claims;
using System.Text.Json;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace GC.Web;

public static class Identity
{
    internal static bool SessionUnavailable(HttpContext http) => http.Items.ContainsKey(typeof(AccountModeration));

    // A short database restart can overlap the OAuth callback. Repeat only the
    // idempotent, subject-locked account step. Never replay an OAuth code.
    private static async Task<(Guid Id,long Version)> CompleteSignIn(HttpContext http,NpgsqlDataSource db,
        string subject,string name,string? avatar)
    {
        for (var attempt=0;;attempt++)
        {
            try
            {
                var id=await Accounts.SignInDiscord(db,subject,name,http.RequestAborted,avatar);
                var version=await AccountModeration.SessionVersion(http,id);
                return (id,version ?? throw new AccountModeration.RestrictedAccountException());
            }
            catch (Exception e) when (attempt<4 && e is NpgsqlException { IsTransient:true } or TimeoutException)
            {
                await Task.Delay(250 << attempt,http.RequestAborted);
            }
        }
    }

    // Mark HTML routes explicitly. API clients must keep receiving HTTP 401/403.
    // This static document contains no profile data. The APIs still check the
    // session version on every request, including after an outage or a revocation.
    private sealed class AccountDocument { }
    internal sealed class ProtectedPage(string? accessMessage = null)
    {
        public string? AccessMessage { get; } = accessMessage;
    }

    private static bool DiscordConfigured(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["Discord:ClientId"]) &&
        !string.IsNullOrWhiteSpace(configuration["Discord:ClientSecret"]) &&
        !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Gc")) &&
        !string.IsNullOrWhiteSpace(configuration["Auth:KeysPath"]);

    private static IResult StartDiscord(HttpContext context, IConfiguration configuration, string destination)
    {
        if (!DiscordConfigured(configuration))
            return Notice("Sign-in unavailable", "Discord sign-in is not configured.", 503);
        if (!context.Request.IsHttps)
            return Notice("Secure connection required", "Open the HTTPS website to sign in.", 400);
        return Results.Challenge(new AuthenticationProperties { RedirectUri = destination, IsPersistent = true }, ["discord"]);
    }

    private static string ReturnPage(string? returnUrl) =>
        returnUrl is { Length: <= 4096 } && returnUrl.StartsWith('/') && RedirectHttpResult.IsLocalUrl(returnUrl)
            ? returnUrl : "/account.html";

    private static IResult Login(string action) => IdentityPage("Sign in", 200, $"""
        <main class="login-layout">
          <section class="login-card" aria-labelledby="login-title">
            <div class="login-banner" aria-hidden="true"></div>
            <div class="login-content">
              <h1 id="login-title">Member sign-in</h1>
              <a class="login-discord" href="{HtmlEncoder.Default.Encode(action)}">
                <img src="/discord.svg" width="21" height="21" alt="">Sign in with Discord
              </a>
            </div>
          </section>
        </main>
        """);

    internal static IResult Notice(string title, string message, int status, bool retry = false) =>
        IdentityPage(title, status, $"""
        <main class="site-page site-notice"><h1>{HtmlEncoder.Default.Encode(title)}</h1><p>{HtmlEncoder.Default.Encode(message)}</p>
        {(retry ? "<p><a href='/auth/discord'>Try Discord sign-in again</a></p>" : "")}</main>
        """);

    private static IResult IdentityPage(string title, int status, string content) =>
        Results.Content($"""
        <!doctype html><html lang="en"><meta charset="utf-8"><meta name="color-scheme" content="dark"><link rel="preload" href="/fonts/Lordcorps.ttf" as="font" type="font/ttf" crossorigin><link rel="preload" href="/fonts/dm-sans-latin.woff2" as="font" type="font/woff2" crossorigin><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{HtmlEncoder.Default.Encode(title)} · Global Conflicts</title><link rel="stylesheet" href="/styles.css?v=site-frame-2"><link rel="stylesheet" href="/site.css?v=member-login-2"><link rel="stylesheet" href="/navigation.css?v=content-aligned-1">
        <body class="field"><header class="quiet-header"></header><script src="/navigation.js?v=shared-header-2"></script>
        {content}</body></html>
        """, "text/html; charset=utf-8", statusCode: status);

    public static void Configure(WebApplicationBuilder builder)
    {
        SteamLink.Configure(builder.Services);
        PatreonLink.Configure(builder.Services);
        builder.Services.AddHostedService<DonationRefresh>();
        var authentication = builder.Services.AddAuthentication("gc-session").AddCookie("gc-session", options =>
        {
            options.Cookie.Name = "__Host-GC.Session";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.ExpireTimeSpan = TimeSpan.FromDays(30);
            options.SlidingExpiration = false;
            options.Events.OnSignedIn = context =>
            {
                SiteNavigation.SetMenuScope(context.HttpContext,true,context.Properties);
                return Task.CompletedTask;
            };
            options.Events.OnSigningOut = context =>
            {
                SiteNavigation.SetMenuScope(context.HttpContext,false);
                return Task.CompletedTask;
            };
            options.Events.OnValidatePrincipal = async context =>
            {
                // Static files do not use account state. Keep them available during a database outage.
                if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<AccountDocument>() is not null) return;
                if (context.HttpContext.GetEndpoint() is null ||
                    context.Request.Path.Value is "/api/health" or "/api/ready" or "/donations.html" or "/api/donations"
                        or "/missions" or "/api/catalog/browse" or "/api/catalog/installations" or "/login" or "/auth/discord")
                { context.RejectPrincipal(); return; }
                var principal = context.Principal!;
                try
                {
                    if (Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
                        && long.TryParse(principal.FindFirstValue("gc_session_version") ?? "0", out var version)
                        && await AccountModeration.SessionVersion(context.HttpContext, id) == version) return;
                }
                catch (Exception e) when (e is NpgsqlException or TimeoutException)
                {
                    // Fail closed on this request. Keep the protected cookie so recovery
                    // can revalidate the session, including bans and forced sign-outs.
                    context.HttpContext.Items[typeof(AccountModeration)]=true;
                    context.RejectPrincipal();
                    return;
                }
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync("gc-session");
            };
            options.Events.OnRedirectToLogin = context =>
            {
                if (SessionUnavailable(context.HttpContext))
                {
                    context.Response.StatusCode=503;
                    context.Response.Headers.RetryAfter="3";
                    return Task.CompletedTask;
                }
                if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<ProtectedPage>() is not null)
                    context.Response.Redirect(QueryHelpers.AddQueryString("/login", "returnUrl",
                        context.Request.PathBase.Add(context.Request.Path).ToUriComponent() + context.Request.QueryString.ToUriComponent()));
                else
                    context.Response.StatusCode = 401;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                var page = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<ProtectedPage>();
                if (page?.AccessMessage is { } message)
                {
                    context.Response.Headers.CacheControl = "no-store";
                    return Notice("Access required", message, StatusCodes.Status403Forbidden).ExecuteAsync(context.HttpContext);
                }
                if (page is not null)
                    context.Response.Redirect(context.Request.PathBase + "/");
                else context.Response.StatusCode = 403;
                return Task.CompletedTask;
            };
        });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("administrator", policy => policy.RequireAuthenticatedUser().AddRequirements(new AdministratorRequirement()));
            options.AddPolicy(AdminMenuRequirement.Policy,p=>p.RequireAuthenticatedUser().AddRequirements(new AdminMenuRequirement()));
            options.AddPolicy(ReportReadRequirement.Policy,p=>p.RequireAuthenticatedUser().AddRequirements(new ReportReadRequirement()));
            options.AddPolicy(ReportWriteRequirement.Policy,p=>p.RequireAuthenticatedUser().AddRequirements(new ReportWriteRequirement()));
            options.AddPolicy(Diagnostics.View, policy => policy.RequireAuthenticatedUser()
                .AddRequirements(new AdministratorRequirement("Discord:DiagnosticsRoleId", "Discord:OperatorRoleId", exact: true)));
            options.AddPolicy(Diagnostics.Operate, policy => policy.RequireAuthenticatedUser()
                .AddRequirements(new AdministratorRequirement("Discord:OperatorRoleId", exact: true)));
            options.AddPolicy(SessionReadRequirement.Policy, policy => policy.RequireAuthenticatedUser().AddRequirements(new SessionReadRequirement()));
            options.AddPolicy(MapReadRequirement.Policy, policy => policy.RequireAuthenticatedUser().AddRequirements(new MapReadRequirement()));
            options.AddPolicy(MapManagementRequirement.Policy, policy => policy.RequireAuthenticatedUser().AddRequirements(new MapManagementRequirement()));
            options.AddPolicy(SessionDeletionRequirement.Policy, policy => policy.RequireAuthenticatedUser().AddRequirements(new SessionDeletionRequirement()));
            options.AddPolicy(EventManagementRequirement.Policy, policy => policy.RequireAuthenticatedUser().AddRequirements(new EventManagementRequirement()));
            options.AddPolicy("manual-mission", policy => policy.RequireAuthenticatedUser().AddRequirements(new ManualMissionRequirement()));
            options.AddPolicy("mission-launch", policy => policy.RequireAuthenticatedUser().AddRequirements(new MissionLaunchRequirement()));
        });
        builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, AdministratorHandler>();
        builder.Services.AddSingleton<DiscordDeveloperAccess>();
        builder.Services.AddSingleton<GameChat>();
        builder.Services.AddSingleton<AdminGameChat>();
        builder.Services.AddHostedService<PayPalReminders>();
        builder.Services.AddSingleton<DiscordRoleGateway>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<DiscordRoleGateway>());
        builder.Services.AddSingleton<RoleReconciliation>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RoleReconciliation>());
        builder.Services.AddSingleton<ServerViewer>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ServerViewer>());
        builder.Services.AddSingleton<AccountRoles>();
        builder.Services.AddSingleton<PlaytimeRoles>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PlaytimeRoles>());
        builder.Services.AddHttpClient("discord-roles", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(3);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordBot (https://new.globalconflicts.net, 1.0)");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
        if (!DiscordConfigured(builder.Configuration)) return;
        var clientId = Required(builder.Configuration, "Discord:ClientId");
        var secret = Required(builder.Configuration, "Discord:ClientSecret");
        _ = Required(builder.Configuration, "ConnectionStrings:Gc");
        var keys = Path.GetFullPath(Required(builder.Configuration, "Auth:KeysPath"));
        PrivatePath.EnsureOutsideWebRoot(keys, builder.Environment.WebRootPath);
        var protection = builder.Services.AddDataProtection().SetApplicationName("GC.Web")
            .PersistKeysToFileSystem(new DirectoryInfo(keys));
        if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
        authentication.AddOAuth("discord", options =>
        {
            options.SignInScheme = "gc-session";
            options.ClientId = clientId; options.ClientSecret = secret;
            options.CallbackPath = "/auth/discord/callback";
            options.AuthorizationEndpoint = "https://discord.com/oauth2/authorize";
            options.TokenEndpoint = "https://discord.com/api/oauth2/token";
            options.UserInformationEndpoint = "https://discord.com/api/users/@me";
            options.Scope.Add("identify");
            options.UsePkce = true; options.SaveTokens = false;
            options.Events.OnCreatingTicket = async context =>
            {
                if (context.Request.Query.TryGetValue("iss", out var issuer) && issuer != "https://discord.com")
                    throw new InvalidOperationException("Unexpected OAuth issuer.");
                using var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
                using var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.HttpContext.RequestAborted));
                var subject = json.RootElement.GetProperty("id").GetString()!;
                if (context.Properties.Items.TryGetValue(MediaConnections.Provider, out var provider) && provider is not null)
                {
                    await MediaConnections.Finish(context, provider, subject);
                    return;
                }
                var name = (json.RootElement.TryGetProperty("global_name", out var global) ? global.GetString() : null)
                    ?? json.RootElement.GetProperty("username").GetString()!;
                var database = context.HttpContext.RequestServices.GetRequiredService<NpgsqlDataSource>();
                var avatar = json.RootElement.TryGetProperty("avatar", out var avatarValue) ? avatarValue.GetString() : null;
                var (id,version) = await CompleteSignIn(context.HttpContext,database,subject,name,avatar);
                var roles = context.HttpContext.RequestServices.GetRequiredService<AccountRoles>();
                var membership = await roles.Display(database,subject,context.HttpContext.RequestAborted);
                if (membership!=null) SiteNavigation.PrepareMenu(context.HttpContext,membership);
                if (context.HttpContext.RequestServices.GetRequiredService<DiscordRoleGateway>()
                    .LiveMember(builder.Configuration["Discord:GuildId"]??"",subject) is { } live)
                    context.HttpContext.RequestServices.GetRequiredService<RoleReconciliation>().Observe(live);
                context.Identity!.AddClaim(new Claim("gc_session_version", version.ToString()));
                context.Identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, id.ToString()));
                context.Identity.AddClaim(new Claim(ClaimTypes.Name, string.IsNullOrWhiteSpace(membership?.DisplayName) ? name : membership.DisplayName));
            };
            options.Events.OnTicketReceived = context =>
            {
                if (context.Properties?.Items.ContainsKey(MediaConnections.Provider) == true)
                {
                    // Linking a channel must never switch or renew the signed-in website account.
                    context.HandleResponse();
                    context.Response.Redirect(context.ReturnUri ?? "/account.html#media");
                }
                return Task.CompletedTask;
            };
            options.Events.OnRemoteFailure = context =>
            {
                context.HandleResponse();
                if (context.Properties?.Items.ContainsKey(MediaConnections.Provider) == true)
                {
                    context.Response.Redirect("/account.html?mediaError=cancelled#media");
                    return Task.CompletedTask;
                }
                var cause = context.Failure?.GetBaseException();
                context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("DiscordSignIn")
                    .LogWarning("Discord sign-in failed ({Cause}, trace {Trace})", cause?.GetType().Name, context.HttpContext.TraceIdentifier);
                if (cause is AccountModeration.RestrictedAccountException)
                    return Notice("Account unavailable", "Access to this website account has been restricted.", 403).ExecuteAsync(context.HttpContext);
                var databaseUnavailable = false;
                for (var error = context.Failure; error is not null; error = error.InnerException)
                    if (error is NpgsqlException or TimeoutException) { databaseUnavailable = true; break; }
                return Notice("Discord sign-in couldn’t finish", databaseUnavailable
                    ? "The account database is unavailable. Please try again shortly."
                    : "Please start sign-in again in this browser.", databaseUnavailable ? 503 : 400, true).ExecuteAsync(context.HttpContext);
            };
        });
    }

    public static void Map(WebApplication app)
    {
        AccountSettingsRoutes.Map(app);
        AccountRoles.Map(app);
        SteamLink.Map(app);
        PatreonLink.Map(app);
        SiteNavigation.Map(app);
        DonationRoutes.Map(app);
        app.MapGet("/account.html", () => Results.File(Path.Combine(app.Environment.WebRootPath, "account.html"), "text/html"))
            .WithMetadata(new AccountDocument(),new ProtectedPage()).RequireAuthorization();
        app.MapGet("/login", (string? returnUrl) => Login(QueryHelpers.AddQueryString("/auth/discord", "returnUrl", ReturnPage(returnUrl))));
        app.MapGet("/auth/discord", (HttpContext context, string? returnUrl) =>
            StartDiscord(context, app.Configuration, ReturnPage(returnUrl)));
        app.MapGet("/insufficient-permissions", () => Notice("Insufficient permissions", "Your Discord account does not have access to this page.", 200));
        app.MapGet("/api/auth/status", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { discordEnabled = DiscordConfigured(app.Configuration), https = context.Request.IsHttps });
        });
        app.MapGet("/api/me", async (HttpContext context, Microsoft.AspNetCore.Authorization.IAuthorizationService authorization) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var database = context.RequestServices.GetService<NpgsqlDataSource>();
            if (database is null) return Results.StatusCode(503);
            if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return Results.Unauthorized();
            var discord = await Accounts.DiscordIdentity(database, id, context.RequestAborted);
            if (discord is null) return Results.Unauthorized();
            return Results.Ok(new { id, name = discord.Value.Name, discordId = discord.Value.Subject,
                isAdmin = (await authorization.AuthorizeAsync(context.User, null, "administrator")).Succeeded });
        }).RequireAuthorization();
        app.MapGet("/api/auth/csrf", (HttpContext context, IAntiforgery antiforgery) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken });
        }).RequireAuthorization();
        app.MapPost("/auth/logout", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            await context.SignOutAsync("gc-session");
            return Results.NoContent();
        }).RequireAuthorization();
    }

    private static string Required(IConfiguration configuration, string name) =>
        !string.IsNullOrWhiteSpace(configuration[name]) ? configuration[name]! : throw new InvalidOperationException(name + " is required.");
}

public static class PrivatePath
{
    public static void EnsureOutsideWebRoot(string path, string webRoot)
    {
        var root = Path.GetFullPath(webRoot).TrimEnd(Path.DirectorySeparatorChar);
        var candidate = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase) || candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Private storage must be outside the public web root.");
    }
}
