using Npgsql;

namespace GC.Worker;

internal static partial class DesktopPublisher
{
    internal static readonly TimeSpan LobbyLimit=TimeSpan.FromMinutes(30);
    internal sealed class RestartLobby(string message,bool expired=false):Exception(message)
    {
        internal bool Expired {get;}=expired;
    }

    // Only a reviewed, single-mod website approval can use a whole-session restart.
    // Timing a batch this way would interrupt siblings that were still uploading.
    internal static async Task<bool> ArmLobby(NpgsqlDataSource db,Guid session)
    {
        await using var arm=db.CreateCommand("""
            UPDATE gc.workshop_releases r SET attempt_deadline=now()+$2::interval,
                -- The earlier publisher could time out after a stop/resume while
                -- still marked "packing". Only reconcile its explicit 30-minute
                -- timeout, never a crash, an API hold or a fresh confirmation.
                recovery_mode=CASE WHEN r.state='queued' AND r.recovery_mode='confirm'
                    AND r.session_id=$1 AND r.approved_by=b.requested_by AND NOT r.dry_run
                    AND r.upload_attempt>0 AND r.processing_until IS NULL
                    AND r.upload_evidence NOT LIKE '%assetVersionUploadPending%'
                    AND r.detail LIKE 'Lobby reached the 30-minute limit. Rechecking Workshop and rebuilding. Restart %'
                    AND EXISTS(SELECT FROM gc.workshop_dispatch d WHERE d.session_id=$1
                        AND d.publish AND d.restart_count>0 AND d.launch_after<=now())
                    THEN '' ELSE r.recovery_mode END
            FROM gc.workshop_runs b
            WHERE b.session_id=$1 AND b.id=r.run_id AND b.state='requested' AND b.publish
                AND b.reviewed AND NOT b.test_packages AND r.mod='Lobby' AND r.state IN ('draft','queued')
                AND NOT r.stop_requested AND r.recovery_mode<>'blocked'
                AND r.revision IS NOT NULL AND r.version IS NOT NULL AND length(r.notes)>0
                AND NOT EXISTS(SELECT FROM gc.workshop_releases other WHERE other.run_id=b.id AND other.id<>r.id)
            """);
        arm.Parameters.AddWithValue(session);
        arm.Parameters.AddWithValue(LobbyLimit);
        return await arm.ExecuteNonQueryAsync()==1;
    }

    // One timer covers Steam, staging, validation, packing, upload and the
    // confirmation poll. Await cancellation all the way through child exit
    // before releasing the desktop lease or scheduling another process.
    internal static async Task LobbyPass(Func<CancellationToken,Task> execute,TimeSpan limit)
    {
        using var deadline=new CancellationTokenSource(limit);
        try {await execute(deadline.Token);}
        catch(Exception) when(deadline.IsCancellationRequested)
        {
            throw new RestartLobby("Lobby reached the 30-minute limit. Rechecking Workshop and rebuilding.",true);
        }
    }
}
