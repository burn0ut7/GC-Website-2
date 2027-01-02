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
        await using var take=db.CreateCommand("""
            UPDATE gc.workshop_dispatch SET started_at=now()
            WHERE started_at IS NULL AND created_at>now()-interval '2 minutes'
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
        // A lost desktop session must never replay an approved upload.
        await using var stale=db.CreateCommand("""
            SELECT session_id FROM gc.workshop_dispatch
            WHERE coalesce(started_at,created_at)<now()-interval '2 minutes'
            """);
        if(await stale.ExecuteScalarAsync(ct) is not Guid old)return;
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var check=new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(583104031)",conn,tx);
        if(await check.ExecuteScalarAsync(ct) is true)
            await Finish(db,old,"Publisher did not connect or exited. Check the Windows sign-in, SteamCMD installation and website task.");
    }

    internal static async Task Finish(NpgsqlDataSource db,Guid session,string reason)
    {
        await using var conn=await db.OpenConnectionAsync();
        await using var tx=await conn.BeginTransactionAsync();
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
