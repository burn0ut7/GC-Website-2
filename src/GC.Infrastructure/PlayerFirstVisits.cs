using Npgsql;

namespace GC.Infrastructure;

public static class PlayerFirstVisits
{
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
