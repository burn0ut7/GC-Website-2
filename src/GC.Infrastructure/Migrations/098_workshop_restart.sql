-- Keep the on-demand website session's retry schedule across process exits.
ALTER TABLE gc.workshop_dispatch
    ADD COLUMN restart_count integer NOT NULL DEFAULT 0 CHECK(restart_count>=0),
    ADD COLUMN launch_after timestamptz;
ALTER TABLE gc.workshop_releases
    ADD COLUMN processing_until timestamptz,
    ADD COLUMN recovery_mode text NOT NULL DEFAULT '' CHECK(recovery_mode IN ('','confirm','blocked'));
