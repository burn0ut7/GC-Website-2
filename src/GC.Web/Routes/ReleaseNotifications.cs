using System.Diagnostics;
using Microsoft.IdentityModel.Tokens;

namespace GC.Web;

internal static class ReleaseNotifications
{
    private const string Scheme = "github-deploy";
    private const string Audience = "https://new.globalconflicts.net/api/deployment/notify";
    private const string Workflow = "burn0ut7/GC-Website-2/.github/workflows/publish-website.yml@refs/heads/main";

    internal static void Configure(WebApplicationBuilder builder)
    {
        builder.Services.AddAuthentication().AddJwtBearer(Scheme, options =>
        {
            options.Authority = "https://token.actions.githubusercontent.com";
            options.Audience = Audience;
            options.MapInboundClaims = false;
            options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
            options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
        });
        builder.Services.AddAuthorizationBuilder().AddPolicy(Scheme, policy => policy
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim("repository_id", "1442766150")
            .RequireClaim("ref", "refs/heads/main")
            .RequireClaim("workflow_ref", Workflow)
            .RequireClaim("event_name", "push", "workflow_dispatch"));
    }

    internal static void Map(WebApplication app, string source)
    {
        app.MapGet("/api/deployment/activity", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!OperatingSystem.IsWindows() || source.Contains('\'')) return Results.StatusCode(503);
            return Results.Ok(Diagnostics.RecentEvents(source, forWorkflow: true));
        }).RequireAuthorization(Scheme);
        app.MapPost("/api/deployment/notify", () =>
        {
            if (!OperatingSystem.IsWindows()) return Results.StatusCode(503);
            EventLog.WriteEntry(source, "GitHub published a website release", EventLogEntryType.Information, 100);
            return Results.Accepted();
        }).RequireAuthorization(Scheme);
    }
}
