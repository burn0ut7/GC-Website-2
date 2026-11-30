using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace GC.Web;

public static class WebMissionLaunch
{
    public sealed record Submission(Guid RequestId);

    public static void Map(WebApplication app)
    {
        bool Configured(out Guid server) => Guid.TryParse(app.Configuration["Ingest:ServerId"], out server) && server != Guid.Empty && app.Configuration.GetValue<bool>("Ingest:Enabled");
        var group = app.MapGroup("/api/mission-launch");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(context);
        });
        group.MapGet("/access", async (HttpContext http, IAuthorizationService auth) =>
            Results.Ok(new { allowed = Configured(out _) && (await auth.AuthorizeAsync(http.User, http, "mission-launch")).Succeeded,
                records = (await auth.AuthorizeAsync(http.User, http, SiteNavigation.AdminPolicy)).Succeeded }));
        group.MapPost("/{id:guid}", async (Guid id, Submission input, HttpContext http, IAntiforgery csrf, CancellationToken ct) =>
        {
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new { error = "Refresh the page and try again." }); }
            var account = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!Guid.TryParse(account, out var user)) return Results.Unauthorized();
            if (!Configured(out var server) || http.RequestServices.GetService<NpgsqlDataSource>() is not {} db)
                return Results.StatusCode(503);
            try
            {
                var request = new MissionSelection.Launch(input.RequestId, id, "website:" + user);
                return Results.Ok(new { status = await MissionSelection.QueueStatus(db, server, request, ct) });
            }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (InvalidOperationException) { return Results.Conflict(); }
        }).RequireAuthorization("mission-launch").RequireRateLimiting("intake");
        group.MapGet("/{id:guid}/{requestId:guid}", async (Guid id, Guid requestId, HttpContext http, CancellationToken ct) =>
        {
            if (!Configured(out var server) || http.RequestServices.GetService<NpgsqlDataSource>() is not {} db)
                return Results.StatusCode(503);
            await using var query = db.CreateCommand("""
                SELECT status FROM gc.mission_launch_requests
                WHERE request_id=$1 AND catalog_id=$2 AND server_id=$3 AND requester_identity=$4
                """);
            query.Parameters.AddWithValue(requestId);
            query.Parameters.AddWithValue(id);
            query.Parameters.AddWithValue(server);
            query.Parameters.AddWithValue("website:" + http.User.FindFirstValue(ClaimTypes.NameIdentifier));
            return await query.ExecuteScalarAsync(ct) is string status ? Results.Ok(new { status }) : Results.NotFound();
        }).RequireAuthorization("mission-launch");
    }
}
