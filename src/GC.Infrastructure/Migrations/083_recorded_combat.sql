-- One small, optional summary per old player snapshot. The raw log stays in
-- session_events. Replacing or deleting the roster also removes its summaries.
-- Keep range sortable without opening assignment JSON for an entire directory.
ALTER TABLE gc.mission_players ADD COLUMN recorded_combat jsonb, ADD COLUMN longest_kill_metres double precision;

-- Snapshots already imported by the previous release may contain native records.
WITH previous AS (
    SELECT p.server_id,p.mission_id,p.identity,max((d #>> '{}')::float8) distance
    FROM gc.mission_players p
    CROSS JOIN LATERAL jsonb_path_query(p.details,'$.assignments[*].service ? (@.version == 3)') s
    CROSS JOIN LATERAL (VALUES (s->'longestPlayerKillMetres'),(s->'longestAIKillMetres')) data(d)
    WHERE jsonb_typeof(d)='number' AND d>'0'::jsonb AND d<='1e20'::jsonb
    GROUP BY p.server_id,p.mission_id,p.identity
)
UPDATE gc.mission_players p SET longest_kill_metres=r.distance FROM previous r
WHERE p.server_id=r.server_id AND p.mission_id=r.mission_id AND p.identity=r.identity;

-- Only completed missions can be projected. A final event batch can arrive before
-- earlier batches. Requeue on late arrival and replace, never increment, the result.
CREATE TABLE gc.combat_backfill (
    server_id uuid NOT NULL, mission_id uuid NOT NULL, started_at bigint NOT NULL,
    stream text NOT NULL DEFAULT 'session' CHECK (stream='session'), revision integer NOT NULL,
    PRIMARY KEY(server_id,mission_id),
    FOREIGN KEY(server_id,mission_id,stream,revision)
        REFERENCES gc.mission_batches(server_id,mission_id,stream,revision) ON DELETE CASCADE
);
CREATE INDEX combat_backfill_newest ON gc.combat_backfill(started_at DESC);

CREATE VIEW gc.closed_combat_sources AS
SELECT s.server_id,s.mission_id,s.started_at,s.revision
FROM gc.mission_batches s
WHERE s.stream='session' AND s.finished
  AND EXISTS (SELECT FROM gc.mission_batches b WHERE b.server_id=s.server_id AND b.mission_id=s.mission_id
              AND b.stream='stats' AND b.finished)
  AND EXISTS (SELECT FROM gc.mission_batches h WHERE h.server_id=s.server_id AND h.mission_id=s.mission_id
              AND h.stream='history' AND h.finished)
  AND EXISTS (SELECT FROM gc.mission_players p WHERE p.server_id=s.server_id AND p.mission_id=s.mission_id);

INSERT INTO gc.combat_backfill(server_id,mission_id,started_at,revision)
SELECT * FROM gc.closed_combat_sources ON CONFLICT DO NOTHING;
