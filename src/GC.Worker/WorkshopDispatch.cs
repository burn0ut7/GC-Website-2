using Npgsql;

namespace GC.Worker;

internal static class WorkshopDispatch
{
    internal static void Start(Guid id)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        dynamic scheduler=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true)!)!;
        scheduler.Connect();
        scheduler.GetFolder(@"\").GetTask("GC Website Workshop").Run(id.ToString("N"));
    }

    internal static async Task Tick(NpgsqlDataSource db,Action<Guid> launch,CancellationToken ct)
    {
        // A stop during launch backoff should free the website immediately.
        await using var cancelled=db.CreateCommand("""
            SELECT session_id FROM gc.workshop_dispatch d WHERE launch_after IS NOT NULL AND started_at IS NULL
              AND NOT EXISTS(SELECT FROM gc.workshop_releases r WHERE r.session_id=d.session_id
                  AND r.state='queued' AND NOT r.stop_requested AND NOT r.dry_run)
            """);
        if(await cancelled.ExecuteScalarAsync(ct) is Guid stopped)
        {
            await Finish(db,stopped,"Relaunch cancelled. No unfinished approvals remain.");
            return;
        }
        await using var take=db.CreateCommand("""
            UPDATE gc.workshop_dispatch SET started_at=now()
            WHERE started_at IS NULL AND coalesce(launch_after,created_at)<=now()
              AND (launch_after IS NOT NULL OR created_at>now()-interval '2 minutes')
            RETURNING session_id
            """);
        if(await take.ExecuteScalarAsync(ct) is Guid session)
        {
            try { launch(session); }
            catch(Exception e)
            {
                Console.Error.WriteLine(e);
                await Finish(db,session,"Windows could not start the Workshop task. Check that the website operator is signed in.");
            }
            return;
        }
        // Reclaim only after Windows had time to start the task AND the old
        // desktop process has released the exclusive publisher lease.
        await using var stale=db.CreateCommand("""
            SELECT session_id FROM gc.workshop_dispatch
            WHERE coalesce(started_at,launch_after,created_at)<now()-interval '2 minutes'
            """);
        if(await stale.ExecuteScalarAsync(ct) is not Guid old)return;
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var check=new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(583104031)",conn,tx);
        if(await check.ExecuteScalarAsync(ct) is true)
            await Finish(db,old,"Publisher did not connect or exited. Check the Windows sign-in, SteamCMD installation and website task.");
    }

    // Fence out late Windows launches with a new session ID. Reuse the original
    // release IDs, approval, SHA, notes, attempt counter and target version.
    static async Task<bool> Relaunch(NpgsqlConnection conn,NpgsqlTransaction tx,Guid session,string reason,bool expired)
    {
        await using var lockRow=new NpgsqlCommand("""
            SELECT restart_count FROM gc.workshop_dispatch WHERE session_id=$1 AND publish FOR UPDATE
            """,conn,tx);
        lockRow.Parameters.AddWithValue(session);
        if(await lockRow.ExecuteScalarAsync() is not int count)return false;
        var next=Guid.NewGuid();
        var delay=TimeSpan.FromSeconds(expired?30:Math.Min(300,30*(1<<Math.Min(count,4))));
        var message=$"{reason} Restart {count+1} in {(int)delay.TotalSeconds} seconds.";
        await using var hold=new NpgsqlCommand("""
            UPDATE gc.workshop_releases SET
                state=CASE WHEN stop_requested AND upload_attempt>0 THEN 'verify'
                           WHEN stop_requested THEN 'cancelled' ELSE 'failed' END,
                detail=CASE WHEN stop_requested THEN 'Retries stopped by an administrator.'
                            ELSE 'Workbench reported a rejection. Check the last attempt.' END,
                retry_at=NULL,upload_phase='',updated_at=now()
            WHERE session_id=$1 AND state IN ('queued','packing','uploading')
              AND (stop_requested OR recovery_mode='blocked')
            """,conn,tx);
        hold.Parameters.AddWithValue(session);
        await hold.ExecuteNonQueryAsync();
        await using var queue=new NpgsqlCommand("""
            UPDATE gc.workshop_releases r SET state='queued',session_id=$2,dry_run=false,
               approved_by=CASE WHEN r.state='draft' THEN (SELECT requested_by FROM gc.workshop_runs WHERE id=r.run_id)
                                ELSE r.approved_by END,
               recovery_mode=CASE WHEN $5 AND r.mod='Lobby' AND r.recovery_mode='confirm'
                       AND r.attempt_deadline IS NOT NULL AND r.attempt_deadline<=clock_timestamp()
                       AND r.upload_attempt>0 AND r.upload_evidence NOT LIKE '%assetVersionUploadPending%'
                       AND (r.state='uploading' OR (r.state='packing' AND r.upload_phase='waiting'
                           AND r.detail LIKE 'Waiting for Workshop to confirm v%'))
                     THEN '' ELSE r.recovery_mode END,
               attempt_deadline=CASE WHEN NOT $5 AND r.recovery_mode='confirm' THEN r.attempt_deadline END,
               updated_at=now(),retry_at=now()+$3::interval,upload_phase='waiting',detail=$4
            WHERE r.revision IS NOT NULL AND r.version IS NOT NULL AND length(r.notes)>0
              AND NOT r.stop_requested AND r.recovery_mode<>'blocked'
              AND ((r.session_id=$1 AND r.state IN ('queued','packing','uploading') AND NOT r.dry_run AND r.approved_by IS NOT NULL)
                OR (r.state='draft' AND r.detail IN ('Selected for publishing.','Approved again. Checking Workshop before resuming.','Retrying the same approved version after the upload timer expired.')
                    AND EXISTS(SELECT FROM gc.workshop_runs b WHERE b.id=r.run_id AND b.session_id=$1
                           AND b.publish AND b.reviewed AND b.state IN ('requested','running'))))
            """,conn,tx);
        queue.Parameters.AddWithValue(session);
        queue.Parameters.AddWithValue(next);
        queue.Parameters.AddWithValue(delay);
        queue.Parameters.AddWithValue(message);
        queue.Parameters.AddWithValue(expired);
        if(await queue.ExecuteNonQueryAsync()==0)return false;
        await using var reset=new NpgsqlCommand("""
            WITH reconnected AS (
                UPDATE gc.workshop_runs SET state='requested',session_id=$2,updated_at=now(),detail=$4,reviewed=true
                  WHERE session_id=$1 AND state IN ('requested','running') AND publish RETURNING id
            )
            UPDATE gc.workshop_dispatch SET session_id=$2,created_at=now(),started_at=NULL,connected=false,
                launch_after=now()+$3::interval,restart_count=restart_count+1 WHERE session_id=$1 AND publish
            """,conn,tx);
        reset.Parameters.AddWithValue(session);
        reset.Parameters.AddWithValue(next);
        reset.Parameters.AddWithValue(delay);
        reset.Parameters.AddWithValue(message);
        await reset.ExecuteNonQueryAsync();
        return true;
    }

    internal static async Task Finish(NpgsqlDataSource db,Guid session,string reason,bool expired=false)
    {
        await using var conn=await db.OpenConnectionAsync();
        await using var tx=await conn.BeginTransactionAsync();
        if(await Relaunch(conn,tx,session,reason,expired))
        {
            await tx.CommitAsync();
            return;
        }
        await using var cmd=new NpgsqlCommand("""
            WITH ended AS (
                DELETE FROM gc.workshop_dispatch WHERE session_id=$1 RETURNING session_id
            ), stopped AS (
                UPDATE gc.workshop_runs SET state='failed',detail=$2,updated_at=now()
                WHERE session_id IN (SELECT session_id FROM ended) AND state IN ('requested','running') RETURNING id
            )
            UPDATE gc.workshop_releases SET updated_at=now(),retry_at=NULL,
                state=CASE state WHEN 'uploading' THEN 'verify' WHEN 'queued' THEN 'draft' ELSE 'failed' END,
                detail=CASE WHEN state='uploading' THEN 'Interrupted upload. Verify Workshop before retrying.' ELSE $2 END
            WHERE (run_id IN (SELECT id FROM stopped) OR session_id IN (SELECT session_id FROM ended))
                AND state IN ('queued','packing','uploading','comparing')
            """,conn,tx);
        cmd.Parameters.AddWithValue(session);
        cmd.Parameters.AddWithValue(reason);
        await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }
}
