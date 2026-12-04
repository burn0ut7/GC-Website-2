-- Game headers may use a mounted addon path, while the catalog stores a resource GUID and path.
CREATE OR REPLACE FUNCTION gc.catalog_resource_path(resource text) RETURNS text
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT nullif(lower(regexp_replace(replace(resource, chr(92), '/'),
        '^(\{[0-9A-Fa-f]{16}\}|\$[^/:]+:)?/*', '')), '')
$$;

CREATE OR REPLACE VIEW gc.catalog_sessions AS
WITH sessions AS (
    SELECT server_id,mission_id,min(started_at) started_at FROM gc.mission_batches GROUP BY server_id,mission_id
    UNION ALL
    SELECT t.server_id,t.mission_id,min((t.header::jsonb->>'startedAt')::bigint)
    FROM gc.telemetry_batches t WHERE NOT EXISTS (
        SELECT 1 FROM gc.mission_batches b WHERE b.server_id=t.server_id AND b.mission_id=t.mission_id)
    GROUP BY t.server_id,t.mission_id
), headers AS (
    SELECT s.*,b.header::jsonb metadata, coalesce(nullif(b.world,''),t.header::jsonb->>'world') world_resource,
        coalesce(nullif(b.header::jsonb->>'scenarioResource',''),b.header::jsonb->>'scenarioPath') scenario
    FROM sessions s LEFT JOIN LATERAL (
        SELECT header,world FROM gc.mission_batches b WHERE b.server_id=s.server_id AND b.mission_id=s.mission_id
        ORDER BY (stream='history') DESC,(stream='stats') DESC,revision DESC LIMIT 1
    ) b ON true
    LEFT JOIN LATERAL (
        SELECT header FROM gc.telemetry_batches t WHERE t.server_id=s.server_id AND t.mission_id=s.mission_id
        AND nullif(b.world,'') IS NULL ORDER BY recording_id,revision LIMIT 1
    ) t ON true
), keys AS (
    SELECT h.*,upper(substring(scenario,'^\{([0-9a-fA-F]{16})\}')) scenario_guid,
        upper(substring(world_resource,'^\{([0-9a-fA-F]{16})\}')) world_guid
    FROM headers h
)
SELECT h.server_id,h.mission_id,h.started_at,h.metadata,
    CASE WHEN c.matches=1 THEN c.id END catalog_id,
    CASE WHEN c.matches=1 THEN c.reason WHEN c.matches>1 THEN 'ambiguous' ELSE 'unmatched' END link_status,
    CASE WHEN h.metadata->>'status' IN ('running','completed','interrupted','crashed') THEN h.metadata->>'status'
         WHEN EXISTS (SELECT 1 FROM gc.telemetry_batches t WHERE t.server_id=h.server_id AND t.mission_id=h.mission_id AND t.record_count>0)
         THEN 'recorded' END play_status
FROM keys h LEFT JOIN LATERAL (
    SELECT id,reason,count(*) OVER (PARTITION BY priority,listed) matches FROM (
        SELECT m.id,m.listed,match.priority,match.reason
        FROM gc.catalog_missions m CROSS JOIN LATERAL (
            SELECT priority,reason FROM (VALUES
                (1,'scenario-guid',m.scenario_guid=h.scenario_guid),
                (2,'exact-scenario-path',h.scenario_guid IS NULL AND gc.catalog_resource_path(h.scenario) = gc.catalog_resource_path(m.scenario_path)),
                (3,'unique-world-guid',h.scenario_guid IS NULL AND m.world_guid=h.world_guid),
                (4,'exact-world-resource',h.scenario_guid IS NULL AND h.world_guid IS NULL AND
                    (m.metadata->'data'->'worldAliases' ? h.world_resource OR gc.catalog_resource_path(h.world_resource) IN
                        (gc.catalog_resource_path(m.metadata->'data'->>'world'),gc.catalog_resource_path(m.metadata->'repositoryFacts'->>'resolvedWorld'))))
            ) AS evidence(priority,reason,matched) WHERE matched ORDER BY priority LIMIT 1
        ) match
    ) candidates ORDER BY priority,listed DESC LIMIT 1
) c ON true;
