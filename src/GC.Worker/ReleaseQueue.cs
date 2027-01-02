using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

internal sealed class ReleaseQueue(NpgsqlDataSource db,ILogger<ReleaseQueue> log) : BackgroundService
{
    internal static string Marker(Guid id,string sha)=>$"GC {sha[..12]} / {id:N}";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if(OperatingSystem.IsWindows() && LobbyLauncherInstall.IsGameHost)
        {
            try {await WorkshopLog.Recover(db,@"C:\Users\Administrator\AppData\Local\GC Workshop",ct);}
            catch(Exception e) when(!ct.IsCancellationRequested){log.LogWarning("Workshop log summary unavailable ({Type})",e.GetType().Name);}
        }
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(10));
        while(await timer.WaitForNextTickAsync(ct))
        {
            try { await Tick(db,ct); }
            catch(Exception e) when(!ct.IsCancellationRequested){log.LogWarning(e,"Workshop comparison unavailable");}
        }
    }

    internal static async Task Tick(NpgsqlDataSource db,CancellationToken ct)
    {
        await WorkshopDispatch.Tick(db,WorkshopDispatch.Start,ct);
        await using var check=db.CreateCommand("""
            SELECT id,mod,revision,version FROM gc.workshop_releases
            WHERE state='verify' AND detail='Checking Workshop…' LIMIT 1
            """);
        await using(var row=await check.ExecuteReaderAsync(ct))
        {
            if(await row.ReadAsync(ct))
            {
                var key=row.GetGuid(0);
                try
                {
                    if(!await DesktopPublisher.Verify(db,key,WorkshopMod.All.Single(m=>m.Key==row.GetString(1)),row.GetString(2),row.GetString(3),ct))
                        await Set(db,key,"verify","No matching release yet. Check Workshop before retrying.",ct);
                }
                catch(Exception) when(!ct.IsCancellationRequested)
                {
                    await Set(db,key,"verify","Workshop unavailable. Recheck later.",ct);
                }
                return;
            }
        }
        await using var claim=db.CreateCommand("""
            UPDATE gc.workshop_releases SET state='failed',detail='Comparison timed out. Prepare a fresh draft.',updated_at=now()
              WHERE state='comparing' AND run_id IS NULL AND updated_at<now()-interval '35 minutes';
            UPDATE gc.workshop_releases SET state='draft',detail='Publisher disconnected before starting. Review again.',updated_at=now()
              WHERE state='queued' AND NOT EXISTS(SELECT FROM gc.workshop_dispatch d WHERE d.session_id=workshop_releases.session_id)
              AND (updated_at<now()-interval '30 minutes' OR NOT EXISTS
              (SELECT 1 FROM gc.workshop_publisher p WHERE p.session_id=workshop_releases.session_id AND seen_at>now()-interval '1 minute'));
            UPDATE gc.workshop_releases SET state='comparing',updated_at=now(),detail='Comparing GitHub with Workshop…'
              WHERE id=(SELECT id FROM gc.workshop_releases WHERE state='requested' ORDER BY created_at LIMIT 1 FOR UPDATE SKIP LOCKED)
              RETURNING id,mod
            """);
        Guid id;
        WorkshopMod mod;
        await using(var r=await claim.ExecuteReaderAsync(ct))
        {
            if(!await r.ReadAsync(ct))return;
            id=r.GetGuid(0);
            mod=WorkshopMod.All.Single(m=>m.Key==r.GetString(1));
        }
        await Compare(db,id,mod,ct);
    }

    internal sealed class ComparisonError(string detail,Exception error):Exception(detail,error);

    internal static async Task Compare(NpgsqlDataSource db,Guid id,WorkshopMod mod,CancellationToken ct)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            var token=timeout.Token;
            var source=ReleaseSource.For(mod);
            await Set(db,id,"comparing","Reading the live Workshop release…",token);
            WorkshopVersion live;
            for(var attempt=1;;attempt++)
            {
                try {live=await WorkshopVersion.Read(mod,token);break;}
                catch(Exception e) when(!token.IsCancellationRequested && attempt<=2 && WorkshopUpload.Temporary(e))
                {
                    var seconds=e is HttpRequestException {StatusCode:System.Net.HttpStatusCode.TooManyRequests}?60:attempt*15;
                    await Set(db,id,"comparing",$"Workshop check unavailable. Trying again in {seconds} seconds.",token);
                    await Task.Delay(TimeSpan.FromSeconds(seconds),token);
                }
            }
            await Set(db,id,"comparing",$"Fetching the GitHub {mod.Branch} branch…",token);
            var sha=await source.Fetch(mod,token);
            await Set(db,id,"comparing","Comparing release files and preparing notes…",token);
            await using var previous=db.CreateCommand("""
                SELECT revision FROM gc.workshop_releases WHERE mod=$1 AND (state='published' OR confirmed_by IS NOT NULL) AND version=$2
                ORDER BY updated_at DESC LIMIT 1
                """);
            previous.Parameters.AddWithValue(mod.Key);
            previous.Parameters.AddWithValue(live.Version);
            var known=await previous.ExecuteScalarAsync(token) as string;
            // Lobby migrated from a divergent dev branch. Never auto-publish across that change.
            if(known!=null && mod.Key=="Lobby" && known!=sha)
            {
                try { await source.Git(token,"merge-base","--is-ancestor",known,sha); }
                catch(IOException) { known=null; }
            }
            var baseline=known??await source.Git(token,"rev-list","--first-parent","-1","--before="+live.Created.ToString("O"),sha);
            var same=known!=null && !await ReleasePackage.Changed(source,mod,known,sha,token);
            var notes=same?"":await source.Notes(mod,baseline,sha,token);
            await using var save=db.CreateCommand("""
                UPDATE gc.workshop_releases SET state=$2,revision=$3,baseline=nullif($4,''),estimated=$5,
                    version=$6,notes=$7,detail=$8,workshop_at=$9,updated_at=now() WHERE id=$1 AND state='comparing'
                """);
            foreach(var v in new object[]{id,same?"current":"draft",sha,baseline,known==null,live.Version,notes,
                same?"No changed release files.":baseline==sha?"No commits since Workshop updated. This branch may be older than the live mod.":
                known==null?"Estimated from Workshop date. Check the notes before publishing.":"Compared with the last verified release."})
                save.Parameters.AddWithValue(v);
            save.Parameters.AddWithValue(live.Created.UtcDateTime);
            await save.ExecuteNonQueryAsync(token);
        }
        catch(Exception e)
        {
            var detail=e switch
            {
                WorkshopPending=>"Workshop is still processing a release or its version records disagree. Check the listing before publishing.",
                HttpRequestException { StatusCode: {} code }=>$"Workshop check returned HTTP {(int)code}. Check the listing before trying again.",
                HttpRequestException=>"Workshop could not be reached. Check the connection and try again.",
                OperationCanceledException=>"The comparison timed out or was interrupted. Try checking for updates again.",
                _=>"Could not compare GitHub and Workshop. Check worker logs and retry."
            };
            await Set(db,id,"failed",detail,CancellationToken.None);
            throw new ComparisonError(detail,e);
        }
    }

    internal static async Task RecordBuildDirectory(NpgsqlDataSource db,Guid id,Guid directory,CancellationToken ct)
    {
        await using var save=db.CreateCommand("""
            UPDATE gc.workshop_releases SET build_directory=$2
              WHERE id=$1 AND (state='packing' OR build_directory IS NULL)
            """);
        save.Parameters.AddWithValue(id);
        save.Parameters.AddWithValue(directory);
        await save.ExecuteNonQueryAsync(ct);
    }

    internal static async Task BeginBuild(NpgsqlDataSource db,Guid id,CancellationToken ct)
    {
        await using var start=db.CreateCommand("""
            UPDATE gc.workshop_releases SET build_started_at=now(),updated_at=now(),detail='Checking the pinned GitHub revision…'
            WHERE id=$1 AND state='packing'
            """);
        start.Parameters.AddWithValue(id);
        if(await start.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Build is no longer active.");
    }

    public static async Task Set(NpgsqlDataSource db,Guid id,string state,string detail,CancellationToken ct,string? version=null,DateTimeOffset? published=null)
    {
        await using var cmd=db.CreateCommand("""
            UPDATE gc.workshop_releases SET state=$2,detail=$3,retry_at=NULL,upload_phase='',
                attempt_deadline=CASE WHEN $2 IN ('packing','uploading') OR
                    ($2='verify' AND stop_requested AND recovery_mode='confirm') THEN attempt_deadline END,version=coalesce(nullif($4,''),version),updated_at=now(),
                workshop_at=coalesce($5,workshop_at),
                publish_seconds=CASE WHEN $2='published' AND state='uploading' AND NOT dry_run AND $5 IS NOT NULL
                    THEN extract(epoch FROM now()-build_started_at) ELSE publish_seconds END,
                test_seconds=CASE WHEN $2='draft' AND state='packing' AND dry_run
                    THEN extract(epoch FROM now()-build_started_at) ELSE test_seconds END
            WHERE id=$1
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(state);
        cmd.Parameters.AddWithValue(detail);
        cmd.Parameters.AddWithValue(version??"");
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.TimestampTz,(object?)published?.UtcDateTime??DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
