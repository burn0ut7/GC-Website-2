-- Evidence is independent of replay batches, log files, display edits and account links.
-- A high-water mark counts simultaneous humans, not character bodies or reconnects.
CREATE TABLE gc.mission_facts (
    server_id uuid NOT NULL, mission_id uuid NOT NULL,
    started_at bigint NOT NULL, history_at bigint, peak integer NOT NULL DEFAULT 0,
    reached_game boolean NOT NULL DEFAULT false, scenario text, scenario_path text,
    historical boolean NOT NULL DEFAULT false, PRIMARY KEY(server_id,mission_id)
);
CREATE INDEX mission_facts_start ON gc.mission_facts(server_id,history_at);
CREATE INDEX mission_launch_start ON gc.mission_launch_requests(server_id,claimed_at) WHERE claimed_at IS NOT NULL;

CREATE FUNCTION gc.mission_evidence(h jsonb) RETURNS TABLE (peak int,game boolean,resource text,path text)
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT greatest(0,(h->>'connectedPlayers')::int,
        (h#>>'{sessionPerformance,peakSampledPlayers}')::int,(h#>>'{gamePerformance,peakSampledPlayers}')::int,
        (SELECT max((v->>'players')::int) FROM jsonb_array_elements(nullif(h->'population','null')) v)),
        coalesce((h->'phases') @> '[{"phase":"GAME"}]'::jsonb,false),
        nullif(h->>'scenarioResource',''),nullif(h->>'scenarioPath','')
$$;

-- History and stats snapshots are cumulative. Only decode the latest of each.
-- Snapshot membership in the original audit, never apply a calendar cut-off to new runs.
WITH latest AS MATERIALIZED (
    SELECT DISTINCT ON (server_id,mission_id,stream) server_id,mission_id,stream,started_at,header
    FROM gc.mission_batches ORDER BY server_id,mission_id,stream,revision DESC
), observed AS (
    SELECT b.*,f.* FROM latest b CROSS JOIN LATERAL gc.mission_evidence(b.header::jsonb) f
)
INSERT INTO gc.mission_facts(server_id,mission_id,started_at,history_at,peak,reached_game,scenario,scenario_path,historical)
SELECT server_id,mission_id,min(started_at),min(started_at) FILTER(WHERE stream='history'),max(peak),
    coalesce(bool_or(game) FILTER(WHERE stream='history'),false),
    max(resource) FILTER(WHERE stream='history'),max(path) FILTER(WHERE stream='history'),true
FROM observed GROUP BY server_id,mission_id;

CREATE FUNCTION gc.update_mission_evidence() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    INSERT INTO gc.mission_facts AS prior(server_id,mission_id,started_at,history_at,peak,reached_game,scenario,scenario_path)
    SELECT NEW.server_id,NEW.mission_id,NEW.started_at,CASE WHEN NEW.stream='history' THEN NEW.started_at END,
        f.peak,NEW.stream='history' AND f.game,CASE WHEN NEW.stream='history' THEN f.resource END,
        CASE WHEN NEW.stream='history' THEN f.path END FROM gc.mission_evidence(NEW.header::jsonb) f
    ON CONFLICT(server_id,mission_id) DO UPDATE SET
        started_at=least(prior.started_at,excluded.started_at),
        history_at=coalesce(prior.history_at,excluded.history_at),peak=greatest(prior.peak,excluded.peak),
        reached_game=prior.reached_game OR excluded.reached_game,
        scenario=coalesce(prior.scenario,excluded.scenario),scenario_path=coalesce(prior.scenario_path,excluded.scenario_path)
    WHERE prior.started_at>excluded.started_at OR prior.peak<excluded.peak OR (excluded.reached_game AND NOT prior.reached_game)
       OR (prior.history_at IS NULL AND excluded.history_at IS NOT NULL)
       OR (prior.scenario IS NULL AND excluded.scenario IS NOT NULL)
       OR (prior.scenario_path IS NULL AND excluded.scenario_path IS NOT NULL);
    RETURN NULL;
END $$;
CREATE TRIGGER capture_mission_evidence AFTER INSERT ON gc.mission_batches FOR EACH ROW
    WHEN (NEW.stream IN ('history','stats') OR NEW.revision=0)
    EXECUTE FUNCTION gc.update_mission_evidence();

-- Prefer an explicit AAR binding. Otherwise require a unique, same-host scenario in
-- the acknowledged launch interval. Quiet launches also compete for that interval.
-- A local launch queue uses a synthetic ID. Old votes lack an explicit capture
-- server and can only use the sole known capture profile for that queue.
CREATE VIEW gc.mission_reporting AS
WITH local_profile AS (
    SELECT CASE WHEN count(DISTINCT aar_capture_server)=1 THEN min(aar_capture_server::text)::uuid END AS id
    FROM gc.mission_launch_requests WHERE server_id='d13fab91-d82d-452e-8796-d10e0e2bf460'
), launches AS MATERIALIZED (
    SELECT request_id,server_id,aar_session,claimed_at,finished_at,
        coalesce(aar_capture_server,CASE WHEN server_id='d13fab91-d82d-452e-8796-d10e0e2bf460' THEN (SELECT id FROM local_profile) ELSE server_id END) AS host,
        CASE WHEN requester_identity='server:postgame-vote' THEN 'vote'
             WHEN aar_status='posted' AND nullif(aar_message,'') IS NOT NULL THEN 'discord'
             WHEN aar_status='pending' THEN 'pending' WHEN aar_status='failed' THEN 'failed'
             ELSE 'quiet' END AS source,
        manifest->>'scenario' AS scenario
    FROM gc.mission_launch_requests WHERE status='completed'
), candidates AS (
    SELECT l.request_id,l.source,f.server_id,f.mission_id,
        count(*) OVER (PARTITION BY l.request_id) AS runs,
        count(*) OVER (PARTITION BY f.server_id,f.mission_id) AS requests
    FROM launches l JOIN gc.mission_facts f ON f.server_id=l.host
      AND f.history_at BETWEEN floor(extract(epoch FROM l.claimed_at))::bigint AND ceil(extract(epoch FROM l.finished_at))::bigint+60
    WHERE l.aar_session IS NULL
      AND (lower(f.scenario)=lower(l.scenario)
        OR (f.scenario ~ '^[0-9a-fA-F]{16}$' AND lower(f.scenario)=lower(substring(l.scenario FROM '^\{([0-9a-fA-F]{16})\}')))
        OR (f.scenario IS NULL AND lower(replace(f.scenario_path,chr(92),'/'))=lower(regexp_replace(replace(l.scenario,chr(92),'/'),'^\{[0-9a-fA-F]{16}\}',''))))
      AND NOT EXISTS (SELECT FROM gc.mission_launch_requests n WHERE n.server_id=l.server_id
        AND n.claimed_at>l.claimed_at AND n.claimed_at<=to_timestamp(f.history_at))
      AND NOT EXISTS (SELECT FROM gc.mission_launch_requests used WHERE used.aar_capture_server=f.server_id AND used.aar_session=f.mission_id)
), matched AS (
    SELECT host AS server_id,aar_session AS mission_id,request_id,source FROM launches WHERE aar_session IS NOT NULL
    UNION ALL SELECT server_id,mission_id,request_id,source FROM candidates WHERE requests=1 AND runs=1
)
SELECT f.*,m.request_id,coalesce(m.source,'unmatched') AS source,
    f.reached_game AND f.peak>=2 AND coalesce(m.source IN ('discord','vote'),false) AS counted
FROM gc.mission_facts f LEFT JOIN matched m USING(server_id,mission_id)
WHERE NOT EXISTS(SELECT FROM gc.deleted_sessions d WHERE d.server_id=f.server_id AND d.mission_id=f.mission_id);

CREATE VIEW gc.reported_missions AS SELECT server_id,mission_id FROM gc.mission_reporting WHERE counted;
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT ON gc.mission_reporting,gc.reported_missions TO gc_web;
    END IF;
END $$;
