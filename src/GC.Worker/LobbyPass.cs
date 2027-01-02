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
    internal static async Task<TimeSpan?> ArmLobby(NpgsqlDataSource db,Guid session)
    {
        // Resume must not give the original transfer another 30 minutes every
        // time an operator pauses or the desktop restarts. Older records only
        // have the send timestamp in the release activity history.
        await using var arm=db.CreateCommand("""
            WITH eligible AS (
                SELECT r.id,CASE WHEN r.recovery_mode='confirm' AND r.upload_attempt>0
                         AND NOT r.dry_run AND r.session_id=$1 AND r.approved_by=b.requested_by
                         AND r.processing_until IS NULL AND r.upload_evidence NOT LIKE '%assetVersionUploadPending%'
                    THEN coalesce(r.attempt_deadline,(
                        SELECT max((event->>'at')::timestamptz)+$2::interval
                        FROM jsonb_array_elements(r.activity) event
                        WHERE event->>'message'='Attempt '||r.upload_attempt||' · uploading v'||r.target_version||' to Workshop.'
                    )) END AS prior_deadline
                FROM gc.workshop_releases r JOIN gc.workshop_runs b ON r.run_id=b.id
                WHERE b.session_id=$1 AND b.state='requested' AND b.publish AND b.reviewed AND NOT b.test_packages
                    AND r.mod='Lobby' AND r.state IN ('draft','queued') AND NOT r.stop_requested AND r.recovery_mode<>'blocked'
                    AND r.revision IS NOT NULL AND r.version IS NOT NULL AND length(r.notes)>0
                    AND NOT EXISTS(SELECT FROM gc.workshop_releases other WHERE other.run_id=b.id AND other.id<>r.id)
                FOR UPDATE OF r
            )
            UPDATE gc.workshop_releases r SET
                attempt_deadline=CASE WHEN e.prior_deadline>now() THEN least(e.prior_deadline,now()+$2::interval)
                                      ELSE now()+$2::interval END,
                recovery_mode=CASE WHEN e.prior_deadline<=now() THEN '' ELSE r.recovery_mode END
            FROM eligible e WHERE e.id=r.id
            RETURNING r.attempt_deadline-clock_timestamp()
            """);
        arm.Parameters.AddWithValue(session);
        arm.Parameters.AddWithValue(LobbyLimit);
        if(await arm.ExecuteScalarAsync() is not TimeSpan remaining)return null;
        return remaining<=TimeSpan.Zero?TimeSpan.FromMilliseconds(1):remaining>LobbyLimit?LobbyLimit:remaining;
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
