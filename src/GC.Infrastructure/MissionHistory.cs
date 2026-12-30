using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

public static class MissionHistory
{
    // One row per (server, mission), including non-playing activity for the history
    // table. Incomplete or idle captures can still contain a real populated GAME.
    // Use the latest stats revision. No identities or role-credit threshold needed.
    internal static readonly string AllRecords = $"""
        WITH linked AS MATERIALIZED ({MissionSessionLinks.Query})
        SELECT s.*,
            CASE WHEN play_status='completed' THEN true
                 WHEN s.metadata->'phases' IS NULL THEN false
                 ELSE EXISTS (
                SELECT FROM (
                    SELECT header::jsonb AS data, started_at FROM gc.mission_batches
                    WHERE server_id=s.server_id AND mission_id=s.mission_id AND stream='stats'
                    ORDER BY revision DESC LIMIT 1
                ) st
                CROSS JOIN LATERAL (
                    SELECT p->>'phase' AS phase,(p->>'sessionSeconds')::float8 AS a,
                        lead((p->>'sessionSeconds')::float8,1,(s.metadata->>'observedSeconds')::float8)
                            OVER (ORDER BY ord) AS b
                    FROM jsonb_array_elements(nullif(s.metadata->'phases','null')) WITH ORDINALITY AS phases(p,ord)
                ) g
                CROSS JOIN LATERAL (
                    SELECT p->>'players' AS players,(p->>'fromSeconds')::float8 AS a,
                        lead((p->>'fromSeconds')::float8,1,(st.data->>'durationSeconds')::float8)
                            OVER (ORDER BY ord) AS b
                    FROM jsonb_array_elements(nullif(st.data->'population','null')) WITH ORDINALITY AS pop(p,ord)
                ) c
                WHERE g.phase='GAME' AND c.players::int>0 AND g.a>=0 AND c.a>=0 AND g.b>g.a AND c.b>c.a
                  AND st.started_at+c.a<s.started_at+g.b AND s.started_at+g.a<st.started_at+c.b
            ) END AS counted
        FROM linked s WHERE s.catalog_id IS NOT NULL AND s.play_status IS NOT NULL
        """;

    internal static readonly string Records = $"""
        SELECT s.* FROM ({AllRecords}) s JOIN gc.catalog_missions m ON m.id=s.catalog_id
        WHERE (s.server_id::text||'/'||s.mission_id::text)<>ALL(m.hidden_plays)
        """;

    // The website and game ballot use exactly the same history. Historical days
    // sort at midnight UTC but are rendered as dates without a fabricated time.
    internal static readonly string Totals = $"""
        WITH native_records AS MATERIALIZED ({Records}),
        native_totals AS (
            SELECT catalog_id, count(*) AS records, count(*) FILTER (WHERE counted) AS plays,
                max(started_at) FILTER (WHERE counted) AS latest,
                max(started_at) FILTER (WHERE play_status<>'idle') AS last_active,
                avg((metadata->>'observedSeconds')::double precision) FILTER (WHERE play_status='completed') AS average_seconds
            FROM native_records GROUP BY catalog_id
        ), plays AS MATERIALIZED (
            SELECT catalog_id,coalesce(n.plays,0)+coalesce(l.plays,0) AS play_count,
                greatest(n.latest,floor(extract(epoch FROM l.last_played))::bigint) AS last_play,
                CASE WHEN n.latest IS NULL OR n.latest<extract(epoch FROM l.last_played)
                     THEN to_char(l.last_day_only,'YYYY-MM-DD') END AS last_day,
                n.average_seconds,n.last_active,coalesce(n.records,0) AS native_records,coalesce(l.plays,0) AS legacy_plays,
                coalesce(l.chart_samples,0) AS chart_samples,l.source_id AS legacy_id,
                coalesce((l.metadata->>'isUnlisted')::boolean OR l.metadata->>'status'='Unavailable'
                    OR l.metadata->>'type'='SEED',false) AS legacy_special
            FROM native_totals n FULL JOIN gc.visible_legacy l USING(catalog_id)
        )
        """;

    public static async Task<object> Archive(NpgsqlDataSource db, string? game, CancellationToken ct)
    {
        if (game is not (null or "reforger" or "arma3")) throw new ArgumentException("Unknown game");
        await using var command = db.CreateCommand("""
            WITH events AS (
                SELECT game,source_id,jsonb_agg(jsonb_strip_nulls(jsonb_build_object(
                    'date',to_char(played_at AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.MS"Z"'),
                    'outcome',outcome,'checkTiming',nullif(timing_review,false),
                    'start',to_char(session_start AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.MS"Z"'),
                    'end',to_char(session_end AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.MS"Z"')))
                    ORDER BY played_at DESC,event_id) AS items
                FROM gc.legacy_mission_plays WHERE game=$1 GROUP BY game,source_id
            )
            SELECT l.source_id,l.name,l.metadata,l.state,l.plays,l.prior_plays,to_char(l.prior_last_day,'YYYY-MM-DD'),
                l.scenario_guid,m.id,coalesce(events.items,'[]'),l.chart_samples
            FROM gc.legacy_totals l LEFT JOIN events USING(game,source_id)
            LEFT JOIN gc.catalog_missions m ON m.repository=l.repository AND m.scenario_guid=l.target_scenario
                AND m.world_guid=l.source_id AND m.listed
            WHERE l.game=$1 ORDER BY lower(l.name),l.source_id
            """);
        command.Parameters.AddWithValue(game ?? "reforger");
        var missions = new List<object>();
        long total=0, linked=0;
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var plays = r.GetInt64(4);
            total+=plays;
            if (!r.IsDBNull(8)) linked+=plays;
            missions.Add(new {
                sourceId=r.GetString(0), name=r.GetString(1), metadata=JsonSerializer.Deserialize<JsonElement>(r.GetString(2)),
                state=r.GetString(3), plays, priorPlays=r.GetInt32(5), priorLastDay=r.IsDBNull(6)?null:r.GetString(6),
                scenarioGuid=r.IsDBNull(7)?null:r.GetString(7), catalogId=r.IsDBNull(8)?(Guid?)null:r.GetGuid(8),
                history=JsonSerializer.Deserialize<JsonElement>(r.GetString(9)), chartSamples=r.GetInt64(10)
            });
        }
        return new { game=game ?? "reforger", total, linked, missions };
    }
}
