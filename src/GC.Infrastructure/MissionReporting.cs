using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

public static class MissionReporting
{
    // No player names, identities, mission names or launch payloads leave this check.
    // The Eastern window only marks the original audit. It never grants eligibility.
    public static async Task<JsonElement> Audit(NpgsqlDataSource db,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            WITH history AS MATERIALIZED (
                SELECT r.*,to_timestamp(coalesce(r.history_at,r.started_at)) AT TIME ZONE 'America/New_York' AS local_time
                FROM gc.mission_reporting r
            ), marked AS (
                SELECT *,historical AND extract(isodow FROM local_time)>=6 AND local_time::time BETWEEN '13:00' AND '21:00' AS protected
                FROM history
            )
            SELECT jsonb_build_object('total',count(*),'counted',count(*) FILTER(WHERE counted),
                'excluded',count(*) FILTER(WHERE NOT counted),
                'fewerThanTwo',count(*) FILTER(WHERE peak<2),'noGame',count(*) FILTER(WHERE NOT reached_game),
                'unverifiedLaunch',count(*) FILTER(WHERE source NOT IN ('discord','vote')),
                'historical',count(*) FILTER(WHERE historical),
                'weekendReview',count(*) FILTER(WHERE protected AND NOT counted),
                'outsideWindow',count(*) FILTER(WHERE historical AND NOT protected AND NOT counted),
                'sources', (SELECT jsonb_agg(summary ORDER BY source) FROM (
                    SELECT source,count(*) AS total,count(*) FILTER(WHERE counted) AS counted,
                        count(*) FILTER(WHERE peak>=2 AND reached_game) AS played,
                        count(*) FILTER(WHERE protected AND peak>=2 AND reached_game) AS weekend
                    FROM marked GROUP BY source
                ) summary),
                'launches',(SELECT jsonb_build_object('completed',count(*),
                    'votes',count(*) FILTER(WHERE requester_identity='server:postgame-vote'),
                    'posted',count(*) FILTER(WHERE aar_status='posted'),
                    'bound',count(*) FILTER(WHERE aar_session IS NOT NULL),
                    'profiles',count(DISTINCT aar_capture_server))
                    FROM gc.mission_launch_requests WHERE status='completed'))
            FROM marked
            """);
        return JsonSerializer.Deserialize<JsonElement>((string)(await q.ExecuteScalarAsync(ct))!);
    }
}
