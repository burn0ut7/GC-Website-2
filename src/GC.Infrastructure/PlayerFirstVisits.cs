using Npgsql;

namespace GC.Infrastructure;

public static class PlayerFirstVisits
{
    public static async Task<Guid?> ResolveServer(NpgsqlDataSource db, string? configured, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return Guid.TryParse(configured, out var id) && id != Guid.Empty ? id : null;

        // Local delivery learns the history ID from the running host's profile.
        await using var query = db.CreateCommand("""
            SELECT server_id FROM gc.game_host_status
            WHERE singleton AND process_started_at IS NOT NULL
              AND checked_at > now() - interval '45 seconds'
            """);
        return await query.ExecuteScalarAsync(token) is Guid server && server != Guid.Empty ? server : null;
    }

    // The legacy firstVisit response now means "offer the tutorial on this connection".
    public static async Task<bool> ShouldOffer(NpgsqlDataSource db, Guid server, Guid identity, CancellationToken token)
    {
        const int tutorialSeconds = 15 * 60;
        await using var query = db.CreateCommand("""
            SELECT EXISTS (
                SELECT FROM gc.mission_batches b
                JOIN gc.mission_players p USING(server_id,mission_id,revision)
                WHERE b.server_id=$1 AND b.stream='stats' AND b.finished AND b.source_complete
                  AND NOT EXISTS (SELECT FROM gc.deleted_sessions d
                      WHERE d.server_id=b.server_id AND d.mission_id=b.mission_id)
            ) AND (
                SELECT coalesce(sum((p.counters::jsonb->>'playSeconds')::numeric),0)
                FROM gc.mission_players p
                JOIN gc.mission_batches b USING(server_id,mission_id,revision)
                WHERE p.server_id=$1 AND lower(p.identity)=$2 AND b.stream='stats'
                  AND NOT EXISTS (SELECT FROM gc.deleted_sessions d
                      WHERE d.server_id=p.server_id AND d.mission_id=p.mission_id)
            ) < $3
            """);
        query.Parameters.AddWithValue(server);
        query.Parameters.AddWithValue(identity.ToString());
        query.Parameters.AddWithValue(tutorialSeconds);
        return await query.ExecuteScalarAsync(token) is true;
    }
}
