-- Applied migrations are checksummed. Remove the retired structures going forward.
DO $$
BEGIN
    IF EXISTS(SELECT FROM gc.server_addon_state WHERE installed IS NOT NULL OR state IN ('requested','applying'))
        OR EXISTS(SELECT FROM gc.workshop_runs WHERE manual AND state IN ('requested','running')) THEN
        RAISE EXCEPTION 'Restore Workshop add-ons before retiring the old installer';
    END IF;
END $$;
DROP TABLE gc.server_addon_state, gc.manual_channel, gc.manual_chunks, gc.manual_packages;
DELETE FROM gc.workshop_runs WHERE manual;
ALTER TABLE gc.workshop_runs
    DROP CONSTRAINT install_only_server_builds, DROP CONSTRAINT manual_never_publishes,
    DROP COLUMN manual_mods, DROP COLUMN install_after_build, DROP COLUMN manual,
    ADD COLUMN reviewed boolean NOT NULL DEFAULT false CHECK (NOT reviewed OR publish);
ALTER TABLE gc.workshop_releases
    ADD COLUMN upload_attempt integer NOT NULL DEFAULT 0 CHECK (upload_attempt>=0),
    ADD COLUMN target_version text,
    ADD COLUMN retry_at timestamptz,
    ADD COLUMN stop_requested boolean NOT NULL DEFAULT false;
