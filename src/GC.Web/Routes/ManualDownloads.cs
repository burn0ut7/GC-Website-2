using Npgsql;

namespace GC.Web;

internal static class ManualDownloads
{
    internal static void Admin(RouteGroupBuilder routes)
    {
        routes.MapGet("/manual/{id:guid}",(Guid id,HttpContext http)=>
        {
            http.Response.Headers.CacheControl="private, no-store";
            return new Archive(id,true);
        });
    }

    internal static void Public(RouteGroupBuilder group,ServerModBandwidth bandwidth)
    {
        group.MapGet("/manual",()=>bandwidth.Metadata(()=>new Manifest()));
        group.MapGet("/manual/{id:guid}",(Guid id)=>bandwidth.Limit(()=>new Archive(id,false)));
    }

    internal static async Task<IResult> Queue(NpgsqlDataSource db,WorkshopAdmin.Request request,Guid user,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand("""
            UPDATE gc.server_addon_state SET state='requested',operation=gen_random_uuid(),
              target=CASE WHEN $1 THEN $2 ELSE NULL END,requested_by=$3,updated_at=now(),
              detail=CASE WHEN $1 THEN 'Waiting to install server files…' ELSE 'Waiting to restore Workshop files…' END
            WHERE (state IN ('idle','failed') OR (state='requested' AND updated_at<now()-interval '2 minutes'))
              AND EXISTS(SELECT FROM gc.game_host_status WHERE checked_at>now()-interval '90 seconds' AND process_started_at IS NULL)
              AND NOT EXISTS(SELECT FROM gc.workshop_runs WHERE state IN ('requested','running'))
              AND NOT EXISTS(SELECT FROM gc.workshop_dispatch)
              AND NOT EXISTS(SELECT FROM gc.workshop_releases WHERE state IN ('queued','packing','uploading'))
              AND NOT EXISTS(SELECT FROM gc.manual_channel WHERE active IS NOT NULL)
              AND (($1 AND installed IS NULL AND EXISTS(SELECT FROM gc.manual_packages p JOIN gc.workshop_runs r
                  ON p.id=r.id WHERE r.state='complete' AND p.id=$2 AND r.manual))
                   OR (NOT $1 AND installed=$2 AND backup IS NOT NULL))
            """);
        cmd.Parameters.AddWithValue(request.Action=="install");
        cmd.Parameters.AddWithValue(request.Id);
        cmd.Parameters.AddWithValue(user);
        return await cmd.ExecuteNonQueryAsync(ct)==1?Results.Ok():Results.Conflict();
    }

    internal static async Task<IResult> Switch(NpgsqlDataSource db,WorkshopAdmin.Request request,Guid user,CancellationToken ct)
    {
        if(!Guid.TryParse(request.Revision,out var expected))return Results.BadRequest();
        await using var cmd=db.CreateCommand("""
            UPDATE gc.manual_channel SET active=CASE WHEN $1 THEN $2 ELSE NULL END,changed_by=$3,changed_at=now()
            WHERE coalesce(active,'00000000-0000-0000-0000-000000000000'::uuid)=$4
              AND (NOT $1 OR EXISTS(SELECT FROM gc.manual_packages p JOIN gc.workshop_runs r ON r.id=p.id
                  WHERE p.id=$2 AND r.state='complete' AND r.manual))
            """);
        cmd.Parameters.AddWithValue(request.Action=="activate");
        cmd.Parameters.AddWithValue(request.Id);
        cmd.Parameters.AddWithValue(user);
        cmd.Parameters.AddWithValue(expected);
        return await cmd.ExecuteNonQueryAsync(ct)==1?Results.Ok():Results.Conflict();
    }

    sealed class Manifest : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            var ct=http.RequestAborted;
            await using var cmd=http.RequestServices.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
                SELECT p.id,p.sha256,p.bytes,p.built_at,p.revisions::text FROM gc.manual_packages p
                JOIN gc.manual_channel c ON c.active=p.id
                """);
            await using var row=await cmd.ExecuteReaderAsync(ct);
            if(!await row.ReadAsync(ct)) {http.Response.StatusCode=204;return;}
            var revisions=System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,string>>(row.GetString(4))!;
            await http.Response.WriteAsJsonAsync(new {id=row.GetGuid(0),sha256=row.GetString(1),
                bytes=row.GetInt64(2),builtAt=row.GetDateTime(3),addons=Infrastructure.WorkshopMod.All.Where(m=>revisions.ContainsKey(m.Key)).Select(m=>m.Id)},ct);
        }
    }

    sealed class Archive(Guid id,bool preview) : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            var ct=http.RequestAborted;
            await using var cmd=http.RequestServices.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
                SELECT p.bytes,c.payload FROM gc.manual_chunks c JOIN gc.manual_packages p ON p.id=c.package
                JOIN gc.workshop_runs r ON r.id=p.id
                WHERE p.id=$1 AND r.state='complete' AND ($2 OR p.id=(SELECT active FROM gc.manual_channel))
                ORDER BY c.part
                """);
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(preview);
            await using var row=await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess,ct);
            if(!await row.ReadAsync(ct)){http.Response.StatusCode=404;return;}
            http.Response.ContentLength=row.GetInt64(0);
            http.Response.ContentType="application/zip";
            http.Response.Headers.ContentDisposition=$"attachment; filename=GC-PC-{id:N}.zip";
            do
            {
                await using var stream=row.GetStream(1);
                await stream.CopyToAsync(http.Response.Body,ct);
            } while(await row.ReadAsync(ct));
        }
    }
}
