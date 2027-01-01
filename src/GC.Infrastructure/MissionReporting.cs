using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

public static class MissionReporting
{
    // No player names, identities, mission names or launch payloads leave this check.
    // The Eastern exception belongs to the original audit cohort only.
    public static async Task<JsonElement> Audit(NpgsqlDataSource db,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            WITH marked AS MATERIALIZED (SELECT * FROM gc.mission_reporting)
            SELECT jsonb_build_object('total',count(*),'counted',count(*) FILTER(WHERE counted),
                'excluded',count(*) FILTER(WHERE NOT counted),
                'fewerThanTwo',count(*) FILTER(WHERE peak<2),'noGame',count(*) FILTER(WHERE NOT reached_game),
                'unverifiedLaunch',count(*) FILTER(WHERE source NOT IN ('discord','vote')),
                'historical',count(*) FILTER(WHERE historical),
                'weekendTotal',count(*) FILTER(WHERE protected),
                'weekendOverride',count(*) FILTER(WHERE protected AND NOT qualified),
                'qualified',count(*) FILTER(WHERE qualified),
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
