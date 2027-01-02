using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;

namespace GC.Web;

public static class WorkshopAdmin
{
    public record Reviewed(Guid Id,string Mod,string Revision,string Notes);
    public record Request(string Mod, string Action, Guid Id, string? Notes, string? Revision, bool Website=false, string? SteamUser=null,Reviewed[]? Selection=null);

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
        start.Parameters.AddWithValue(request.Action is "sync" or "publish" or "selected");
        start.Parameters.AddWithValue(request.SteamUser?.Trim()??"");
        return await start.ExecuteNonQueryAsync(ct)==1?session:null;
    }

    // A previous build lost its retry when Workbench held the log on exit. Only
    // recover a recorded watchdog timeout or a verified Workshop processing
    // deadline for the latest explicitly approved release.
    // Operations cannot supply a new commit, author, version, notes or approval.
    internal static async Task<IResult> ResumeTimeout(string mod,string version,NpgsqlDataSource db,CancellationToken ct)
    {
        if(!WorkshopMod.All.Any(m=>m.Key==mod))return Results.BadRequest();
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        var session=await Reserve(conn,tx,new(mod,"publish",Guid.Empty,null,null,true),ct);
        if(session is null)return Results.Conflict();
        await using var resume=new NpgsqlCommand("""
            WITH approved AS (
                SELECT r.id,r.approved_by FROM gc.workshop_releases r
                WHERE r.mod=$1 AND r.target_version=$2 AND r.recovery_mode=''
                    AND NOT EXISTS(SELECT FROM gc.workshop_releases newer WHERE newer.mod=r.mod AND newer.created_at>r.created_at)
                    AND NOT r.dry_run AND NOT r.stop_requested AND r.approved_by IS NOT NULL
                    AND r.revision IS NOT NULL AND r.version IS NOT NULL AND r.upload_attempt>0
                    AND r.updated_at BETWEEN now()-interval '24 hours' AND now()-interval '1 minute'
                    AND ((r.state='verify' AND r.detail='Stopped while reading the Workbench upload log. Check Workshop for the release reference before retrying.'
                    AND r.upload_evidence='No recognized upload error in the Workbench log.'
                    AND EXISTS(SELECT FROM jsonb_array_elements(r.activity) evt
                        WHERE evt->>'message' = 'Attempt '||r.upload_attempt||' · uploading v'||r.target_version||' to Workshop.'
                          AND r.updated_at-(evt->>'at')::timestamptz BETWEEN interval '719 seconds' AND interval '725 seconds'))
                      OR (r.state='failed' AND r.processing_until IS NOT NULL
                          AND r.upload_evidence LIKE '%assetVersionUploadPending%'
                          AND r.detail='Workshop was still processing a previous upload. No further attempts are running.'))
                    AND EXISTS(SELECT FROM gc.workshop_runs prev WHERE prev.id=r.run_id AND prev.publish
                        AND prev.state='failed' AND prev.requested_by=r.approved_by)
                FOR UPDATE
            ), recovery AS (
                INSERT INTO gc.workshop_runs(id,session_id,requested_by,publish,reviewed,detail)
                SELECT $3,$4,approved_by,true,true,'Resuming the approved timeout with a fresh Workshop check.'
                FROM approved ON CONFLICT DO NOTHING RETURNING id
            )
            UPDATE gc.workshop_releases SET state='draft',updated_at=now(),session_id=$4,
                run_id=(SELECT id FROM recovery),detail='Retrying the same approved version after the upload timer expired.'
            WHERE id=(SELECT id FROM approved) AND EXISTS(SELECT FROM recovery)
            """,conn,tx);
        resume.Parameters.AddWithValue(mod);
        resume.Parameters.AddWithValue(version);
        resume.Parameters.AddWithValue(Guid.NewGuid());
        resume.Parameters.AddWithValue(session.Value);
        if(await resume.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
        await tx.CommitAsync(ct);
        return Results.Ok(new {mod,version,resumed=true});
    }

    // An explicit, non-replayable site-owner request can resume one already
    // reviewed Lobby upload after its recorded Workshop hold has expired.
    // The ordinary timeout recovery route never clears an administrator stop.
    internal static async Task<IResult> RetryApprovedLobby(ClaimsPrincipal principal,string version,string revision,
        Guid build,DateTimeOffset stopped,NpgsqlDataSource db,CancellationToken ct)
    {
        // The route also requires the production operations workflow's OIDC policy.
        // Never allow collaborators, re-runs, or a different repository owner.
        if(principal.FindFirst("actor_id")?.Value!="46172991" ||
           principal.FindFirst("repository_owner_id")?.Value!="46172991" ||
           principal.FindFirst("run_attempt")?.Value!="1" ||
           !long.TryParse(principal.FindFirst("run_id")?.Value,out var operation) || operation<=0)
            return Results.StatusCode(403);
        if(build==Guid.Empty || revision.Length!=40 || stopped.Offset!=TimeSpan.Zero)return Results.BadRequest();
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        var session=await Reserve(conn,tx,new("Lobby","publish",Guid.Empty,null,null,true),ct);
        if(session is null)return Results.Conflict();
        await using var resume=new NpgsqlCommand("""
            WITH approved AS (
                SELECT r.id,r.approved_by FROM gc.workshop_releases r
                JOIN gc.workshop_runs b ON r.run_id=b.id
                WHERE r.mod='Lobby' AND r.state='verify' AND r.stop_requested AND NOT r.dry_run
                  AND r.revision=$1 AND r.target_version=$2 AND r.build_directory=$3 AND r.updated_at=$4
                  AND r.updated_at BETWEEN now()-interval '24 hours' AND now()
                  AND r.approved_by=b.requested_by AND b.publish AND b.reviewed AND b.state='failed'
                  AND r.version IS NOT NULL AND r.upload_attempt>0 AND r.recovery_mode=''
                  AND r.processing_until<=now() AND r.upload_evidence LIKE '%assetVersionUploadPending%'
                  AND r.detail='Further attempts stopped. Recheck Workshop for the last upload.'
                  AND NOT EXISTS(SELECT FROM gc.workshop_releases other WHERE other.mod=r.mod AND other.created_at>r.created_at)
                FOR UPDATE OF r
            ), retry AS (
                INSERT INTO gc.workshop_runs(id,session_id,requested_by,publish,reviewed,detail)
                SELECT $5,$6,approved_by,true,true,$7 FROM approved ON CONFLICT DO NOTHING RETURNING id
            )
            UPDATE gc.workshop_releases SET state='draft',stop_requested=false,session_id=$6,run_id=$5,
              retry_at=NULL,upload_phase='',updated_at=now(),detail='Approved again. Checking Workshop before resuming.'
            WHERE id=(SELECT id FROM approved) AND EXISTS(SELECT FROM retry)
            """,conn,tx);
        resume.Parameters.AddWithValue(revision);
        resume.Parameters.AddWithValue(version);
        resume.Parameters.AddWithValue(build);
        resume.Parameters.AddWithValue(stopped.UtcDateTime);
        resume.Parameters.AddWithValue(Guid.NewGuid());
        resume.Parameters.AddWithValue(session.Value);
        resume.Parameters.AddWithValue("Site owner requested a retry of the approved Lobby build. Operations run "+operation+".");
        if(await resume.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
        await tx.CommitAsync(ct);
        return Results.Ok(new {mod="Lobby",version,resumed=true,operation});
    }

    // The website administrator action binds the displayed release to the
    // original immutable revision.
    static async Task<IResult> ResumeStopped(NpgsqlDataSource db,Guid user,Request request,CancellationToken ct)
    {
        if(!request.Website || request.Id==Guid.Empty || string.IsNullOrEmpty(request.Revision))return Results.BadRequest();
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        var session=await Reserve(conn,tx,request with {Action="publish"},ct);
        if(session is null)return Results.Conflict();
        await using var resume=new NpgsqlCommand("""
            WITH approved AS (
                SELECT id FROM gc.workshop_releases r
                WHERE id=$1 AND mod=$2 AND revision=$3 AND state='verify' AND stop_requested
                  AND NOT dry_run AND approved_by IS NOT NULL AND version IS NOT NULL AND target_version IS NOT NULL
                  AND upload_attempt>0 AND recovery_mode<>'blocked' AND detail<>'Checking Workshop…'
                  AND NOT EXISTS(SELECT FROM gc.workshop_releases newer WHERE newer.mod=r.mod AND newer.created_at>r.created_at)
                FOR UPDATE
            ), new_run AS (
                INSERT INTO gc.workshop_runs(id,session_id,requested_by,publish,reviewed,detail)
                SELECT $4,$5,$6,true,true,'Resuming a stopped release. Checking Workshop before sending.'
                FROM approved ON CONFLICT DO NOTHING RETURNING id
            )
            UPDATE gc.workshop_releases SET state='draft',stop_requested=false,approved_by=$6,
                session_id=$5,run_id=$4,updated_at=now(),retry_at=NULL,upload_phase='',
                detail='Approved again. Checking Workshop before resuming.'
            WHERE id=(SELECT id FROM approved) AND EXISTS(SELECT FROM new_run)
            """,conn,tx);
        resume.Parameters.AddWithValue(request.Id);
        resume.Parameters.AddWithValue(request.Mod);
        resume.Parameters.AddWithValue(request.Revision);
        resume.Parameters.AddWithValue(Guid.NewGuid());
        resume.Parameters.AddWithValue(session.Value);
        resume.Parameters.AddWithValue(user);
        if(await resume.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
        await tx.CommitAsync(ct);
        return Results.Ok();
    }

    static async Task<IResult> StartRun(NpgsqlDataSource db,Guid user,Request request,CancellationToken ct)
    {
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        var action=request.Action;
        var reviewed=action=="selected";
        var selection=request.Selection??[];
        if(reviewed && (selection.Length is <1 or >5 || selection.Any(x=>x==null ||
            !WorkshopMod.All.Any(m=>m.Key==x.Mod) || string.IsNullOrWhiteSpace(x.Revision) ||
            string.IsNullOrWhiteSpace(x.Notes) || x.Notes.Length>1800 || x.Notes.Contains('\0')) ||
            selection.Select(x=>x.Mod).Distinct().Count()!=selection.Length))return Results.BadRequest();
        var run=Guid.NewGuid();
        var session=await Reserve(connection,tx,request,ct);
        await using var reserve=new NpgsqlCommand("""
            INSERT INTO gc.workshop_runs(id,session_id,requested_by,publish,test_packages,reviewed)
            SELECT $1,p.session_id,$2,$3,$4,$6 FROM (
              SELECT session_id FROM gc.workshop_publisher
              WHERE steamcmd AND full_test AND seen_at>now()-interval '30 seconds' AND (enabled OR NOT $3)
              AND NOT EXISTS(SELECT FROM gc.workshop_dispatch)
              UNION ALL SELECT $5::uuid WHERE $5 IS NOT NULL
            ) p
            ON CONFLICT DO NOTHING
            """,connection,tx);
        reserve.Parameters.AddWithValue(run);
        reserve.Parameters.AddWithValue(user);
        reserve.Parameters.AddWithValue(action=="sync" || reviewed);
        reserve.Parameters.AddWithValue(action=="rehearse");
        reserve.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,(object?)session??DBNull.Value);
        reserve.Parameters.AddWithValue(reviewed);
        if(await reserve.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
        if(reviewed)
        {
            // An explicit selection is tied to the exact drafts and notes on screen. Never
            // silently replace it with a fresh scan or approve other estimated baselines.
            foreach(var draft in selection.OrderBy(x=>x.Mod))
            {
                await using var pick=new NpgsqlCommand("""
                    UPDATE gc.workshop_releases SET run_id=$1,notes=$2,updated_at=now(),detail='Selected for publishing.'
                    WHERE id=$3 AND mod=$4 AND revision=$5 AND state='draft' AND version IS NOT NULL
                    """,connection,tx);
                pick.Parameters.AddWithValue(run);
                pick.Parameters.AddWithValue(draft.Notes.Trim());
                pick.Parameters.AddWithValue(draft.Id);
                pick.Parameters.AddWithValue(draft.Mod);
                pick.Parameters.AddWithValue(draft.Revision);
                if(await pick.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
            }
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
        var added=await create.ExecuteNonQueryAsync(ct);
        if(added==0 || (action=="rehearse" && added!=WorkshopMod.All.Length))return Results.Conflict();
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
                  'run',(SELECT row_to_json(latest) FROM (SELECT id,state,detail,created_at,publish,test_packages,reviewed,activity,
                    extract(epoch FROM (CASE WHEN state IN ('requested','running') THEN now() ELSE updated_at END)-created_at)::int AS elapsed
                    FROM gc.workshop_runs ORDER BY created_at DESC LIMIT 1) latest),
                  'agent',(SELECT CASE WHEN enabled THEN 'publish' ELSE 'test' END FROM gc.workshop_publisher
                           WHERE seen_at > now()-interval '30 seconds'),
                  'jobs',coalesce((SELECT json_agg(j ORDER BY j.created_at DESC) FROM (
                    SELECT id,mod,created_at,state,revision,baseline,estimated,version,notes,detail,dry_run,run_id,target_version,upload_attempt,upload_phase,upload_evidence,retry_at,stop_requested,processing_until,
                        recovery_mode,attempt_deadline,replace(build_directory::text,'-','') AS build_directory,workshop_at,publish_seconds,test_seconds,updated_at,
                        (state='draft' AND updated_at<now()-interval '1 hour' AND run_id IS NOT NULL) AS stale,
                        CASE WHEN n=1 THEN activity END AS activity,
                        CASE WHEN state IN ('packing','uploading') THEN extract(epoch FROM now()-build_started_at)::int END AS elapsed
                    FROM (SELECT *,row_number() OVER(PARTITION BY mod ORDER BY created_at DESC) AS n
                          FROM gc.workshop_releases) r WHERE n<=12
                  ) j),'[]'))::text
                """);
            var catalog=http.RequestServices.GetService<ServerModCatalog>()?.List();
            var installed=WorkshopMod.All.ToDictionary(m=>m.Key,m=>catalog?.FirstOrDefault(a=>a.Id==m.Id)?.Version);
            return Results.Ok(new {mods=WorkshopMod.All,installed,status=System.Text.Json.JsonSerializer.Deserialize<object>((string)(await q.ExecuteScalarAsync(ct))!)});
        });
        routes.MapPost("", async Task<IResult> (Request request, HttpContext http, IAntiforgery csrf, NpgsqlDataSource db, CancellationToken ct) =>
        {
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user)) return Results.Unauthorized();
            if(request.SteamUser?.Trim() is {Length:>0} login && (!System.Text.RegularExpressions.Regex.IsMatch(login,@"\A[a-zA-Z0-9_]{2,64}\z") ||
                login.Equals("anonymous",StringComparison.OrdinalIgnoreCase)))return Results.BadRequest();
            if(request.Action is "scan" or "sync" or "rehearse" or "selected")return await StartRun(db,user,request,ct);
            if (!WorkshopMod.All.Any(m=>m.Key==request.Mod)) return Results.BadRequest();
            if(request.Action=="resume")return await ResumeStopped(db,user,request,ct);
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
                "stop" => """
                    UPDATE gc.workshop_releases SET stop_requested=true,updated_at=now(),
                      state=CASE WHEN state<>'queued' THEN state WHEN upload_attempt>0 THEN 'verify' ELSE 'cancelled' END,
                      retry_at=NULL,
                      detail=CASE WHEN state='queued' THEN 'Automatic relaunch stopped.'
                        ELSE 'Stopping retries. Any current attempt may still complete.' END
                    WHERE mod=@mod AND id=@id AND state IN ('queued','packing','uploading') AND NOT dry_run AND NOT stop_requested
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
                      session_id=p.session_id,dry_run=@test,build_started_at=null,stop_requested=false,upload_attempt=0,retry_at=NULL,target_version=NULL,upload_phase='',detail='Waiting for the desktop publisher.'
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
