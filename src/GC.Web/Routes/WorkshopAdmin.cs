using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;

namespace GC.Web;

public static class WorkshopAdmin
{
    public record Request(string Mod, string Action, Guid Id, string? Notes, string? Revision);

    static async Task<IResult> StartRun(NpgsqlDataSource db,Guid user,string action,CancellationToken ct)
    {
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        var run=Guid.NewGuid();
        await using var reserve=new NpgsqlCommand("""
            INSERT INTO gc.workshop_runs(id,session_id,requested_by,publish,test_packages)
            SELECT $1,session_id,$2,$3,$4 FROM gc.workshop_publisher
            WHERE steamcmd AND full_test AND seen_at>now()-interval '30 seconds' AND (enabled OR NOT $3)
            ON CONFLICT DO NOTHING
            """,connection,tx);
        reserve.Parameters.AddWithValue(run);
        reserve.Parameters.AddWithValue(user);
        reserve.Parameters.AddWithValue(action=="sync");
        reserve.Parameters.AddWithValue(action=="rehearse");
        if(await reserve.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
        await using var replace=new NpgsqlCommand("""
            UPDATE gc.workshop_releases SET state='cancelled',detail='Superseded by another scan.',updated_at=now()
            WHERE run_id IS NOT NULL AND state='draft'
            """,connection,tx);
        await replace.ExecuteNonQueryAsync(ct);
        await using var create=new NpgsqlCommand("""
            INSERT INTO gc.workshop_releases(id,mod,requested_by,run_id,state,detail)
            SELECT gen_random_uuid(),name,$1,$2,'comparing','Waiting for game and Workbench updates.'
              FROM unnest($3::text[]) AS name ON CONFLICT DO NOTHING
            """,connection,tx);
        create.Parameters.AddWithValue(user);
        create.Parameters.AddWithValue(run);
        create.Parameters.AddWithValue(WorkshopMod.All.Select(m=>m.Key).ToArray());
        if(await create.ExecuteNonQueryAsync(ct)!=WorkshopMod.All.Length)return Results.Conflict();
        await tx.CommitAsync(ct);
        return Results.Ok();
    }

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
                  'steamcmd',coalesce((SELECT steamcmd FROM gc.workshop_publisher),false),
                  'fullTest',coalesce((SELECT full_test FROM gc.workshop_publisher),false),
                  'run',(SELECT row_to_json(latest) FROM (SELECT id,state,detail,created_at,publish,test_packages FROM gc.workshop_runs ORDER BY created_at DESC LIMIT 1) latest),
                  'agent',(SELECT CASE WHEN enabled THEN 'publish' ELSE 'test' END FROM gc.workshop_publisher
                           WHERE seen_at > now()-interval '30 seconds'),
                  'jobs',coalesce((SELECT json_agg(j ORDER BY j.created_at DESC) FROM (
                    SELECT id,mod,created_at,state,revision,baseline,estimated,version,notes,detail,dry_run,run_id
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
            if(request.Action is "scan" or "sync" or "rehearse")return await StartRun(db,user,request.Action,ct);
            if (!WorkshopMod.All.Any(m=>m.Key==request.Mod)) return Results.BadRequest();
            var notes=request.Notes?.Trim()??"";
            if (request.Action is "test" or "publish" && (notes.Length is 0 or > 1800 || notes.Contains('\0'))) return Results.BadRequest();
            var sql=request.Action switch {
                "baseline" => """
                    UPDATE gc.workshop_releases SET state='current',confirmed_by=@userId,updated_at=now(),
                      detail='Operator confirmed this commit matches Workshop.'
                    WHERE mod=@mod AND id=@id AND state='draft' AND estimated AND revision=@revision
                    AND NOT EXISTS(SELECT FROM gc.workshop_runs WHERE state IN ('requested','running'))
                    """,
                "prepare" => """
                    INSERT INTO gc.workshop_releases(id,mod,requested_by)
                    SELECT @id,@mod,@userId WHERE NOT EXISTS(SELECT FROM gc.workshop_runs WHERE state IN ('requested','running'))
                    ON CONFLICT DO NOTHING
                    """,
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
                    AND NOT EXISTS(SELECT FROM gc.workshop_runs WHERE state IN ('requested','running'))
                    """,
                "test" or "publish" => """
                    UPDATE gc.workshop_releases r SET state='queued',approved_by=@userId,updated_at=now(),notes=@notes,
                      session_id=p.session_id,dry_run=@test,detail='Waiting for the desktop publisher.'
                    FROM gc.workshop_publisher p WHERE r.id=@id AND r.mod=@mod AND r.state='draft' AND r.revision=@revision
                    AND p.seen_at>now()-interval '30 seconds' AND (@test OR p.enabled)
                    AND NOT EXISTS(SELECT FROM gc.workshop_runs WHERE state IN ('requested','running'))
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
