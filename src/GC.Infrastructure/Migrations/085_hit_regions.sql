-- Seven optional anatomical totals per participant, independent of the replay.
-- The existing background queue processes one closed session at a time.
ALTER TABLE gc.mission_players ADD COLUMN hit_regions jsonb;
-- One sparse session event sequence -> anatomical region index on the final
-- statistics batch. No positions, identities or copies of event payloads.
ALTER TABLE gc.mission_batches ADD COLUMN hit_locations jsonb;
INSERT INTO gc.combat_backfill(server_id,mission_id,started_at,revision)
SELECT * FROM gc.closed_combat_sources ON CONFLICT DO NOTHING;
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT UPDATE(hit_locations) ON gc.mission_batches TO gc_worker;
    END IF;
END $$;
