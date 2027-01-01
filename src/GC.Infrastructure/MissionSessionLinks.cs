namespace GC.Infrastructure;

internal static class MissionSessionLinks
{
    // A mounted addon path and a catalog resource can identify the same scenario or world.
    private static string Path(string field) =>
        $$"""nullif(lower(regexp_replace(replace({{field}},chr(92),'/'), '^(\{[0-9A-Fa-f]{16}\}|\$[^/:]+:)?/*', '')), '')""";

    internal static readonly string Query = WithSessions("""
            SELECT server_id,mission_id,min(started_at) started_at FROM gc.mission_batches GROUP BY server_id,mission_id
            UNION ALL
            SELECT t.server_id,t.mission_id,min((t.header::jsonb->>'startedAt')::bigint)
            FROM gc.telemetry_batches t WHERE t.mission_id IS NOT NULL AND NOT EXISTS (
                SELECT 1 FROM gc.mission_batches b WHERE b.server_id=t.server_id AND b.mission_id=t.mission_id)
            GROUP BY t.server_id,t.mission_id
            """);

    internal static readonly string Reported = WithSessions(
        "SELECT server_id,mission_id,started_at FROM gc.mission_reporting WHERE counted");

    // Keep resource matching and ambiguity handling identical for date-scoped reports.
    internal static string WithSessions(string source) => $$"""
        WITH sessions AS (
            {{source}}
        ), headers AS (
            SELECT s.*,CASE WHEN e.fields IS NULL THEN b.header::jsonb ELSE coalesce(b.header::jsonb,'{}'::jsonb) || e.fields END metadata, coalesce(nullif(b.world,''),t.header::jsonb->>'world') world_resource,
                coalesce(nullif(b.header::jsonb->>'scenarioResource',''),b.header::jsonb->>'scenarioPath') scenario
            FROM sessions s LEFT JOIN gc.session_edits e USING(server_id,mission_id) LEFT JOIN LATERAL (
                -- A run can have thousands of revisions. Use the last key in each
                -- stream, then choose the authoritative stream among those three.
                SELECT latest.header,latest.world
                FROM (VALUES ('history',1),('stats',2),('session',3)) streams(stream,priority)
                CROSS JOIN LATERAL (
                    SELECT header,world FROM gc.mission_batches b
                    WHERE b.server_id=s.server_id AND b.mission_id=s.mission_id AND b.stream=streams.stream
                    ORDER BY b.revision DESC LIMIT 1
                ) latest ORDER BY streams.priority LIMIT 1
            ) b ON true
            LEFT JOIN LATERAL (
                SELECT header FROM gc.telemetry_batches t WHERE t.server_id=s.server_id AND t.mission_id=s.mission_id
                AND nullif(b.world,'') IS NULL ORDER BY recording_id,revision LIMIT 1
            ) t ON true
        ), keys AS MATERIALIZED (
            SELECT h.*,{{Path("scenario")}} scenario_path,{{Path("world_resource")}} world_path,upper(substring(scenario,'^\{([0-9a-fA-F]{16})\}')) scenario_guid,
                upper(substring(world_resource,'^\{([0-9a-fA-F]{16})\}')) world_guid
            FROM headers h
        ), catalog AS MATERIALIZED (
            SELECT id,listed,world_guid,metadata->'data'->'worldAliases' aliases,
                {{Path("scenario_path")}} scenario_key,{{Path("metadata->'data'->>'world'")}} world_key,
                {{Path("metadata->'repositoryFacts'->>'resolvedWorld'")}} resolved_key
            FROM gc.catalog_missions
        )
        SELECT h.server_id,h.mission_id,h.started_at,h.metadata,h.world_resource,
            CASE WHEN c.matches=1 THEN c.id END catalog_id,
            CASE WHEN c.matches=1 THEN c.reason WHEN c.matches>1 THEN 'ambiguous' ELSE 'unmatched' END link_status,
            CASE WHEN h.metadata->>'status' IN ('completed','interrupted','crashed') THEN h.metadata->>'status'
                 WHEN h.metadata->>'connectedPlayers'='0' THEN 'idle'
                 WHEN coalesce(h.metadata->>'status','') IN ('running','pregame','') AND activity.last_received <= now()-interval '30 minutes' AND (h.metadata->>'status' IN ('running','pregame') OR
                     (NOT EXISTS (SELECT FROM gc.telemetry_batches t WHERE t.server_id=h.server_id AND t.mission_id=h.mission_id AND t.closed)
                      AND NOT EXISTS (SELECT FROM gc.mission_batches b WHERE b.server_id=h.server_id AND b.mission_id=h.mission_id AND b.finished)))
                 THEN 'incomplete'
                 WHEN h.metadata->>'status' IN ('running','pregame') THEN 'running'
                 WHEN EXISTS (SELECT 1 FROM gc.telemetry_batches t WHERE t.server_id=h.server_id AND t.mission_id=h.mission_id AND t.record_count>0)
                 THEN 'recorded' END play_status
        FROM keys h LEFT JOIN LATERAL (
            SELECT max(last_received) last_received FROM (
                SELECT max(received_at) last_received FROM gc.ingest_receipts
                WHERE server_id=h.server_id AND stream IN ('history','stats','session') AND recording_id=h.mission_id
                GROUP BY server_id,stream,recording_id
                UNION ALL
                -- Look up receipts by this mission's distinct recording IDs.
                SELECT max(recent.received_at) FROM (
                    SELECT DISTINCT t.recording_id FROM gc.telemetry_batches t
                    WHERE t.server_id=h.server_id AND t.mission_id=h.mission_id
                ) keys CROSS JOIN LATERAL (
                    SELECT max(r.received_at) AS received_at FROM gc.ingest_receipts r
                    WHERE r.server_id=h.server_id AND r.stream='telemetry' AND r.recording_id=keys.recording_id
                    GROUP BY r.server_id,r.stream,r.recording_id
                ) recent
            ) receipts
            WHERE coalesce(h.metadata->>'status','') IN ('running','pregame','')
              AND coalesce(h.metadata->>'connectedPlayers','')<>'0'
        ) activity ON true LEFT JOIN LATERAL (
            SELECT id,reason,count(*) OVER (PARTITION BY priority,listed) matches FROM (
                -- An explicit scenario GUID takes precedence, even if unknown.
                -- Defer path normalization and alias expansion to the fallback.
                SELECT m.id,m.listed,1 AS priority,'scenario-guid' AS reason
                FROM gc.catalog_missions m WHERE m.scenario_guid=h.scenario_guid
                UNION ALL
                -- Choose the strongest evidence per candidate without sorting a
                -- three-row table for every mission and catalog entry.
                SELECT m.id,m.listed,match.priority,CASE match.priority
                    WHEN 2 THEN 'exact-scenario-path' WHEN 3 THEN 'unique-world-guid'
                    WHEN 4 THEN 'exact-world-resource' END
                FROM catalog m CROSS JOIN LATERAL (
                    SELECT CASE
                        WHEN h.scenario_path=m.scenario_key THEN 2
                        WHEN m.world_guid=h.world_guid THEN 3
                        WHEN h.world_guid IS NULL AND (m.aliases ? h.world_resource OR
                            h.world_path IN (m.world_key,m.resolved_key)) THEN 4
                    END AS priority
                ) match WHERE h.scenario_guid IS NULL AND match.priority IS NOT NULL
            ) candidates ORDER BY priority,listed DESC LIMIT 1
        ) c ON true
        """;
}
