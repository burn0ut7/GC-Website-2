-- The game ends before the server unloads the world. A completed GAME with
-- POSTGAME and final stats is usable even when the two streams stay open.
CREATE OR REPLACE VIEW gc.closed_combat_sources AS
SELECT b.server_id,b.mission_id,s.started_at,s.revision
FROM gc.mission_batches b
CROSS JOIN LATERAL (
    SELECT started_at,revision FROM gc.mission_batches s
    WHERE s.server_id=b.server_id AND s.mission_id=b.mission_id AND s.stream='session'
    ORDER BY revision DESC LIMIT 1
) s
CROSS JOIN LATERAL (
    SELECT finished,header FROM gc.mission_batches h
    WHERE h.server_id=b.server_id AND h.mission_id=b.mission_id AND h.stream='history'
    ORDER BY revision DESC LIMIT 1
) h
WHERE b.stream='stats' AND b.finished
  AND (h.finished OR h.header::jsonb @> '{"status":"completed","phases":[{"phase":"GAME"},{"phase":"POSTGAME"}]}')
  AND EXISTS (SELECT FROM gc.mission_players p WHERE p.server_id=b.server_id AND p.mission_id=b.mission_id);

-- Include older server runs as well as any late deliveries during the upgrade.
INSERT INTO gc.combat_backfill(server_id,mission_id,started_at,revision)
SELECT * FROM gc.closed_combat_sources ON CONFLICT DO NOTHING;
