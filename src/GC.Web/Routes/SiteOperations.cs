using System.Diagnostics;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace GC.Web;

internal static class SiteOperations
{
    private const string Scheme = "github-operations";
    private const string Audience = "https://new.globalconflicts.net/api/operations";
    private const string Workflow = "burn0ut7/GC-Website-2/.github/workflows/site-operations.yml@refs/heads/main";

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
            .AddAuthenticationSchemes(Scheme).RequireAuthenticatedUser()
            .RequireClaim("repository_id", "1442766150").RequireClaim("ref", "refs/heads/main")
            .RequireClaim("workflow_ref", Workflow).RequireClaim("event_name", "workflow_dispatch"));
    }

    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/operations").RequireAuthorization(Scheme);
        group.MapGet("/diagnostics", Diagnostics.OperationReport);
        group.MapPost("/update", () => Signal(110));
        group.MapPost("/restart", () => Signal(111));
        group.MapPost("/refresh-missions", async (NpgsqlDataSource db, CancellationToken ct) =>
        {
            await using var notify = db.CreateCommand("NOTIFY gc_refresh_missions");
            await notify.ExecuteNonQueryAsync(ct);
            return Results.Accepted();
        });
    }

    private static IResult Signal(int eventId)
    {
        var source = Environment.GetEnvironmentVariable("GC_IIS_UPDATE_EVENT");
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(source)
            || Environment.GetEnvironmentVariable("GC_MANUAL_UPDATE_EVENT") != "110"
            || (eventId == 111 && Environment.GetEnvironmentVariable("GC_RESTART_EVENT") != "111"))
            return Results.StatusCode(503);
        EventLog.WriteEntry(source, "GitHub operator requested website maintenance", EventLogEntryType.Information, eventId);
        return Results.Accepted();
    }
}
