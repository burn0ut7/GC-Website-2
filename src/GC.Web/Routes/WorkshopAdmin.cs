using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;

namespace GC.Web;

public static class WorkshopAdmin
{
    public record Request(string Mod, string Action, Guid Id, string? Notes, string? Revision, bool Website=false, string? SteamUser=null);

    // Reserve a unique desktop session in the same transaction as its approved job.
    static async Task<Guid?> Reserve(NpgsqlConnection connection,NpgsqlTransaction tx,Request request,CancellationToken ct)
    {
        if(!request.Website)return null;
        var session=Guid.NewGuid();
        await using var start=new NpgsqlCommand("""
            INSERT INTO gc.workshop_dispatch(session_id,publish,steam_user)
            SELECT $1,$2,$3 WHERE NOT EXISTS(SELECT FROM gc.workshop_publisher WHERE seen_at>now()-interval '30 seconds')
            AND NOT EXISTS(SELECT FROM gc.workshop_runs WHERE state IN ('requested','running'))
            AND NOT EXISTS(SELECT FROM gc.workshop_releases WHERE state IN ('queued','packing','uploading'))
            ON CONFLICT DO NOTHING
            """,connection,tx);
        start.Parameters.AddWithValue(session);
        start.Parameters.AddWithValue(request.Action is "sync" or "publish");
        start.Parameters.AddWithValue(request.SteamUser?.Trim()??"");
        return await start.ExecuteNonQueryAsync(ct)==1?session:null;
    }

    static async Task<IResult> StartRun(NpgsqlDataSource db,Guid user,Request request,CancellationToken ct)
    {
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        var install=request.Action=="build-install";
        var action=request.Action;
        var selection=install ? request.Mod?.Split(',')??[] : Array.Empty<string>();
        if(install && (selection.Length==0 || selection.Length!=WorkshopMod.All.Count(m=>selection.Contains(m.Key))))
            return Results.BadRequest();
        if(install)
        {
            await using var ready=new NpgsqlCommand("""
                SELECT EXISTS(SELECT FROM gc.game_host_status WHERE checked_at>now()-interval '90 seconds' AND process_started_at IS NULL)
                  AND NOT EXISTS(SELECT FROM gc.manual_channel WHERE active IS NOT NULL)
                  AND EXISTS(SELECT FROM gc.server_addon_state a LEFT JOIN gc.manual_packages p ON p.id=a.installed
                    WHERE a.installed IS NULL OR (a.backup IS NOT NULL AND p.revisions ?& $1
                      AND (SELECT count(*) FROM jsonb_object_keys(p.revisions))=cardinality($1)))
                """,connection,tx);
            ready.Parameters.AddWithValue(selection);
            if(await ready.ExecuteScalarAsync(ct) is not true)return Results.Conflict();
        }
        var run=Guid.NewGuid();
        var session=await Reserve(connection,tx,request,ct);
        await using var reserve=new NpgsqlCommand("""
            INSERT INTO gc.workshop_runs(id,session_id,requested_by,publish,test_packages,manual,manual_mods,install_after_build)
            SELECT $1,p.session_id,$2,$3,$4,$6,$7,$8 FROM (
              SELECT session_id FROM gc.workshop_publisher
              WHERE steamcmd AND full_test AND seen_at>now()-interval '30 seconds' AND (enabled OR NOT $3)
              AND NOT EXISTS(SELECT FROM gc.workshop_dispatch)
              UNION ALL SELECT $5::uuid WHERE $5 IS NOT NULL
            ) p
            ON CONFLICT DO NOTHING
            """,connection,tx);
        reserve.Parameters.AddWithValue(run);
        reserve.Parameters.AddWithValue(user);
        reserve.Parameters.AddWithValue(action=="sync");
        reserve.Parameters.AddWithValue(action=="rehearse");
        reserve.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,(object?)session??DBNull.Value);
        reserve.Parameters.AddWithValue(install);
        reserve.Parameters.AddWithValue(selection);
        reserve.Parameters.AddWithValue(install);
        if(await reserve.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
        if(install)
        {
            await tx.CommitAsync(ct);
            return Results.Ok();
        }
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
        ManualDownloads.Admin(routes);
        routes.MapGet("", async (HttpContext http, NpgsqlDataSource db, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="private, no-store";
            await using var q = db.CreateCommand("""
                SELECT json_build_object(
                  'files',(SELECT json_build_object('installed',installed,'target',target,'state',state,'detail',detail,
                      'updated',updated_at,'offline',EXISTS(SELECT FROM gc.game_host_status
                        WHERE checked_at>now()-interval '90 seconds' AND process_started_at IS NULL))
                      FROM gc.server_addon_state),
                  'manual', (SELECT json_build_object('active',active,'packages',coalesce((
                      SELECT json_agg(p ORDER BY p.built_at DESC) FROM gc.manual_packages p
                      JOIN gc.workshop_runs r ON r.id=p.id WHERE r.state='complete'
                  ),'[]')) FROM gc.manual_channel),
                  'lastBuild',(SELECT row_to_json(b) FROM (
                    SELECT id,state,detail,manual_mods,created_at,updated_at,activity,
                      extract(epoch FROM (CASE WHEN state IN ('requested','running') THEN now() ELSE updated_at END)-created_at)::int AS elapsed
                    FROM gc.workshop_runs WHERE manual ORDER BY created_at DESC LIMIT 1) b),
                  'dispatch',EXISTS(SELECT FROM gc.workshop_dispatch),
                  'timings',coalesce((SELECT json_object_agg(t.mod,t) FROM (
                    SELECT mod,max(workshop_at) AS last_published,
                        count(publish_seconds) AS samples,avg(publish_seconds) AS average_seconds,
                        (array_agg(publish_seconds ORDER BY updated_at DESC) FILTER(WHERE publish_seconds IS NOT NULL))[1] AS last_seconds,
                        (array_agg(test_seconds ORDER BY build_started_at DESC) FILTER(WHERE test_seconds IS NOT NULL))[1] AS last_test
                    FROM gc.workshop_releases GROUP BY mod
                  ) t),'{}'),
                  'steamcmd',coalesce((SELECT steamcmd FROM gc.workshop_publisher),false),
                  'fullTest',coalesce((SELECT full_test FROM gc.workshop_publisher),false),
                  'run',(SELECT row_to_json(latest) FROM (SELECT id,state,detail,created_at,publish,test_packages,manual,activity,
                    extract(epoch FROM (CASE WHEN state IN ('requested','running') THEN now() ELSE updated_at END)-created_at)::int AS elapsed
                    FROM gc.workshop_runs ORDER BY created_at DESC LIMIT 1) latest),
                  'agent',(SELECT CASE WHEN enabled THEN 'publish' ELSE 'test' END FROM gc.workshop_publisher
                           WHERE seen_at > now()-interval '30 seconds'),
                  'jobs',coalesce((SELECT json_agg(j ORDER BY j.created_at DESC) FROM (
                    SELECT id,mod,created_at,state,revision,baseline,estimated,version,notes,detail,dry_run,run_id,
                        workshop_at,publish_seconds,test_seconds,updated_at,CASE WHEN n=1 THEN activity END AS activity,
                        CASE WHEN state IN ('packing','uploading') THEN extract(epoch FROM now()-build_started_at)::int END AS elapsed
                    FROM (SELECT *,row_number() OVER(PARTITION BY mod ORDER BY created_at DESC) AS n
                          FROM gc.workshop_releases) r WHERE n<=12
                  ) j),'[]'))::text
                """);
            var catalog=http.RequestServices.GetService<ServerModCatalog>()?.List();
            var installed=WorkshopMod.All.ToDictionary(m=>m.Key,m=>catalog?.FirstOrDefault(a=>a.Id==m.Id)?.Version);
            var serverBuilds=WorkshopMod.All.Where(m=>catalog?.Any(a=>a.Id==m.Id && a.ServerBuild)==true)
                .Select(m=>m.Key).ToArray();
            return Results.Ok(new {mods=WorkshopMod.All,installed,serverBuilds,status=System.Text.Json.JsonSerializer.Deserialize<object>((string)(await q.ExecuteScalarAsync(ct))!)});
        });
        routes.MapPost("", async Task<IResult> (Request request, HttpContext http, IAntiforgery csrf, NpgsqlDataSource db, CancellationToken ct) =>
        {
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user)) return Results.Unauthorized();
            if(request.SteamUser?.Trim() is {Length:>0} login && (!System.Text.RegularExpressions.Regex.IsMatch(login,@"\A[a-zA-Z0-9_]{2,64}\z") ||
                login.Equals("anonymous",StringComparison.OrdinalIgnoreCase)))return Results.BadRequest();
            // An old open tab promised a private build. Never silently replace files on that request.
            if(request.Action=="manual")return Results.Conflict("Reload Mod releases and choose Build and install.");
            if(request.Action is "install" or "restore")
                return await ManualDownloads.Queue(db,request,user,ct);
            if(request.Action is "disable")
                return await ManualDownloads.Switch(db,request,user,ct);
            if(request.Action is "build-install" or "sync" or "publish" or "rehearse" or "scan" or "test")
            {
                await using var guard=db.CreateCommand("""
                    SELECT EXISTS(SELECT FROM gc.server_addon_state WHERE state IN ('requested','applying')
                        AND (state='applying' OR updated_at>now()-interval '2 minutes') OR ($1 AND installed IS NOT NULL))
                    """);
                guard.Parameters.AddWithValue(request.Action is "sync" or "publish");
                if(await guard.ExecuteScalarAsync(ct) is true)return Results.Conflict();
            }
            if(request.Action is "build-install" or "scan" or "sync" or "rehearse")return await StartRun(db,user,request,ct);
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
                      session_id=p.session_id,dry_run=@test,build_started_at=null,detail='Waiting for the desktop publisher.'
                    FROM (SELECT session_id FROM gc.workshop_publisher WHERE seen_at>now()-interval '30 seconds'
                          AND (@test OR enabled) AND NOT EXISTS(SELECT FROM gc.workshop_dispatch)
                          UNION ALL SELECT @session::uuid WHERE @session IS NOT NULL) p
                    WHERE r.id=@id AND r.mod=@mod AND r.state='draft' AND r.revision=@revision
                    AND NOT EXISTS(SELECT FROM gc.workshop_runs WHERE state IN ('requested','running'))
                    """,
                _ => null
            };
            if(sql is null) return Results.BadRequest();
            await using var connection=await db.OpenConnectionAsync(ct);
            await using var tx=await connection.BeginTransactionAsync(ct);
            await using var q=new NpgsqlCommand(sql,connection,tx);
            if(request.Action is "test" or "publish")
            {
                var session=await Reserve(connection,tx,request,ct);
                q.Parameters.AddWithValue("session",NpgsqlTypes.NpgsqlDbType.Uuid,(object?)session??DBNull.Value);
            }
            q.Parameters.AddWithValue("id",request.Action=="prepare"?Guid.NewGuid():request.Id);
            q.Parameters.AddWithValue("mod",request.Mod);
            q.Parameters.AddWithValue("userId",user);
            q.Parameters.AddWithValue("notes",notes);
            q.Parameters.AddWithValue("test",request.Action=="test");
            q.Parameters.AddWithValue("revision",request.Revision??"");
            if(await q.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
            await tx.CommitAsync(ct);
            return Results.Ok();
        });
    }
}
