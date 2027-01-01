-- A recovered session log may arrive without revision zero. Keep the key
-- available to the all-dates archive even if no history or stats ever arrive.
CREATE FUNCTION gc.observe_partial_session() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    INSERT INTO gc.mission_facts(server_id,mission_id,started_at)
        VALUES(NEW.server_id,NEW.mission_id,NEW.started_at) ON CONFLICT DO NOTHING;
    RETURN NULL;
END $$;
CREATE TRIGGER capture_partial_session AFTER INSERT ON gc.mission_batches FOR EACH ROW
    WHEN (NEW.stream='session' AND NEW.revision>0) EXECUTE FUNCTION gc.observe_partial_session();
INSERT INTO gc.mission_facts(server_id,mission_id,started_at)
SELECT b.server_id,b.mission_id,min(b.started_at) FROM gc.mission_batches b
WHERE b.stream='session' AND NOT EXISTS(SELECT FROM gc.mission_facts f WHERE f.server_id=b.server_id AND f.mission_id=b.mission_id)
GROUP BY b.server_id,b.mission_id ON CONFLICT DO NOTHING;

-- Freeze the exception to the original audit population captured by 088.
-- Use the historical launch clock in Eastern local time, including daylight time.
-- The regular rule still applies at any hour, on any day, to new missions.
CREATE OR REPLACE VIEW gc.mission_reporting AS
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
    -- Keep each lookup inside one launch's indexed timestamp range. Flattening
    -- this join compares every unbound launch against every run on that host.
    FROM launches l CROSS JOIN LATERAL (
        SELECT server_id,mission_id,history_at,scenario,scenario_path
        FROM gc.mission_facts WHERE server_id=l.host
          AND history_at BETWEEN floor(extract(epoch FROM l.claimed_at))::bigint AND ceil(extract(epoch FROM l.finished_at))::bigint+60
        OFFSET 0
    ) f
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
       w.qualified OR w.protected AS counted,w.protected,w.qualified
FROM gc.mission_facts f LEFT JOIN matched m USING(server_id,mission_id)
CROSS JOIN LATERAL (
    SELECT to_timestamp(coalesce(f.history_at,f.started_at)) AT TIME ZONE 'America/New_York' AS local_time
) t CROSS JOIN LATERAL (
    SELECT f.historical AND extract(isodow FROM t.local_time)>=6
        AND t.local_time::time BETWEEN '13:00' AND '21:00' AS protected,
        f.reached_game AND f.peak>=2 AND coalesce(m.source IN ('discord','vote'),false) AS qualified
) w
WHERE NOT EXISTS(SELECT FROM gc.deleted_sessions d WHERE d.server_id=f.server_id AND d.mission_id=f.mission_id);

-- Keep the Member and Voter phase, population and verified-time requirements.
-- Both the role synchronizer and the displayed time now start from counted runs.
CREATE OR REPLACE VIEW gc.eligible_play AS
WITH latest AS (
    SELECT DISTINCT ON (server_id,mission_id)
        server_id,mission_id,started_at,revision,source_complete,header::jsonb AS data
    FROM gc.mission_batches WHERE stream='stats'
    ORDER BY server_id,mission_id,revision DESC
), windows AS MATERIALIZED (
    SELECT s.server_id,s.mission_id,s.revision,s.started_at,game.periods * populated.periods AS periods,
        game.voting * populated.periods AS voting
    FROM latest s CROSS JOIN LATERAL (
        SELECT started_at,source_complete,header::jsonb AS data
        FROM gc.mission_batches h
        WHERE h.server_id=s.server_id AND h.mission_id=s.mission_id AND h.stream='history'
        ORDER BY revision DESC LIMIT 1
    ) h
    CROSS JOIN LATERAL (
        SELECT range_agg(span) FILTER (WHERE phase='GAME') AS periods, range_agg(span) AS voting
        FROM (
            SELECT item->>'phase' AS phase,(item->>'sessionSeconds')::float8 AS a,
                lead((item->>'sessionSeconds')::float8,1,(h.data->>'observedSeconds')::float8) OVER (ORDER BY ord) AS b
            FROM jsonb_array_elements(h.data->'phases') WITH ORDINALITY AS p(item,ord)
        ) phases
        CROSS JOIN LATERAL (SELECT tstzrange(to_timestamp(h.started_at+a),to_timestamp(h.started_at+b),'[)') AS span) bounds
        WHERE phase IN ('BRIEFING','GAME','POSTGAME') AND b>a AND a>=0
    ) game
    CROSS JOIN LATERAL (
        SELECT range_agg(tstzrange(to_timestamp(s.started_at+a),to_timestamp(s.started_at+b),'[)')) AS periods
        FROM (
            SELECT (item->>'players')::int AS players,(item->>'fromSeconds')::float8 AS a,
                lead((item->>'fromSeconds')::float8,1,(s.data->>'durationSeconds')::float8) OVER (ORDER BY ord) AS b
            FROM jsonb_array_elements(s.data->'population') WITH ORDINALITY AS p(item,ord)
        ) changes WHERE players>=3 AND b>a AND a>=0
    ) populated
    WHERE s.source_complete AND h.source_complete
      AND h.data->>'hostKind'='dedicated' AND s.data->>'playtimeBasis'='connectedDuringGame'
      AND EXISTS (SELECT FROM gc.reported_missions d WHERE d.server_id=s.server_id AND d.mission_id=s.mission_id)
), assignments AS (
    SELECT g.steam_id,w.periods,w.voting,spans.played
    FROM windows w JOIN gc.mission_players p USING(server_id,mission_id,revision)
    JOIN gc.verified_game_identities g ON g.identity::text=lower(p.identity)
    CROSS JOIN LATERAL (
        SELECT range_agg(tstzrange(
            to_timestamp(w.started_at+(a->>'fromSeconds')::float8),
            to_timestamp(w.started_at+(a->>'untilSeconds')::float8),'[)')) AS played
        FROM jsonb_array_elements(p.details->'assignments') a
        WHERE (a->>'untilSeconds')::float8 > (a->>'fromSeconds')::float8
          AND (a->>'fromSeconds')::float8 >= 0
    ) spans
    WHERE w.voting IS NOT NULL
)
SELECT steam_id,coalesce(range_agg(played * periods),'{}'::tstzmultirange) AS periods,
    range_agg(played * voting) AS voting_periods
FROM assignments WHERE played && voting GROUP BY steam_id;
