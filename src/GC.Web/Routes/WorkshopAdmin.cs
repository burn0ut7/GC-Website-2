using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;

namespace GC.Web;

public static class WorkshopAdmin
{
    public record Request(string Mod, string Action, Guid Id, string? Notes, string? Revision);

    public static void Map(WebApplication app, RouteGroupBuilder admin)
    {
        app.MapGet("/admin/workshop", () => Results.File(Path.Combine(AppContext.BaseDirectory,"Pages","workshop.html"),"text/html"))
            .WithMetadata(new Identity.ProtectedPage()).RequireAuthorization(SiteNavigation.AdminPolicy);
        var routes = admin.MapGroup("/workshop");
        routes.MapGet("", async (HttpContext http, NpgsqlDataSource db, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="private, no-store";
            await using var q = db.CreateCommand("""
                SELECT json_build_object(
                  'agent',(SELECT CASE WHEN enabled THEN 'publish' ELSE 'test' END FROM gc.workshop_publisher
                           WHERE seen_at > now()-interval '30 seconds'),
                  'jobs',coalesce((SELECT json_agg(j ORDER BY j.created_at DESC) FROM (
                    SELECT id,mod,created_at,state,revision,baseline,estimated,version,notes,detail,dry_run
                    FROM (SELECT *,row_number() OVER(PARTITION BY mod ORDER BY created_at DESC) AS n
                          FROM gc.workshop_releases) r WHERE n<=12
                  ) j),'[]'))::text
                """);
            return Results.Ok(new {mods=WorkshopMod.All, status=System.Text.Json.JsonSerializer.Deserialize<object>((string)(await q.ExecuteScalarAsync(ct))!)});
        });
        routes.MapPost("", async Task<IResult> (Request request, HttpContext http, IAntiforgery csrf, NpgsqlDataSource db, CancellationToken ct) =>
        {
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user)) return Results.Unauthorized();
            if (!WorkshopMod.All.Any(m=>m.Key==request.Mod)) return Results.BadRequest();
            var notes=request.Notes?.Trim()??"";
            if (request.Action is "test" or "publish" && (notes.Length is 0 or > 1800 || notes.Contains('\0'))) return Results.BadRequest();
            var sql=request.Action switch {
                "prepare" => "INSERT INTO gc.workshop_releases(id,mod,requested_by) VALUES(@id,@mod,@userId) ON CONFLICT DO NOTHING",
                "recheck" => """
                    UPDATE gc.workshop_releases SET detail='Checking Workshop…',updated_at=now()
                    WHERE mod=@mod AND id=@id AND state='verify'
                    """,
                "abandon" => """
                    UPDATE gc.workshop_releases SET state='failed',updated_at=now(),detail='Operator confirmed no publication.'
                    WHERE mod=@mod AND id=@id AND state='verify' AND detail<>'Checking Workshop…'
                    """,
                "cancel" => """
                    UPDATE gc.workshop_releases SET state='cancelled',updated_at=now(),detail='Cancelled by administrator.'
                    WHERE mod=@mod AND id=@id AND state IN ('requested','draft','queued')
                    """,
                "test" or "publish" => """
                    UPDATE gc.workshop_releases r SET state='queued',approved_by=@userId,updated_at=now(),notes=@notes,
                      session_id=p.session_id,dry_run=@test,detail='Waiting for the desktop publisher.'
                    FROM gc.workshop_publisher p WHERE r.id=@id AND r.mod=@mod AND r.state='draft' AND r.revision=@revision
                    AND p.seen_at>now()-interval '30 seconds' AND (@test OR p.enabled)
                    """,
                _ => null
            };
            if(sql is null) return Results.BadRequest();
            await using var q=db.CreateCommand(sql);
            q.Parameters.AddWithValue("id",request.Action=="prepare"?Guid.NewGuid():request.Id);
            q.Parameters.AddWithValue("mod",request.Mod);
            q.Parameters.AddWithValue("userId",user);
            q.Parameters.AddWithValue("notes",notes);
            q.Parameters.AddWithValue("test",request.Action=="test");
            q.Parameters.AddWithValue("revision",request.Revision??"");
            return await q.ExecuteNonQueryAsync(ct)==1 ? Results.Ok() : Results.Conflict();
        });
    }
}
