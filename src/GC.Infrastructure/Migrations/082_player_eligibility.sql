-- Keep the same Member and Voter windows. Merge intervals inside each roster
-- entry before sorting by Steam ID, carrying both windows through the join.
-- Intersecting a union with a fixed window distributes over its members.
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
      AND NOT EXISTS (SELECT FROM gc.deleted_sessions d WHERE d.server_id=s.server_id AND d.mission_id=s.mission_id)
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
