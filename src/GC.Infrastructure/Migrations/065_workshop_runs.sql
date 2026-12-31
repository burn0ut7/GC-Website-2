ALTER TABLE gc.workshop_publisher ADD COLUMN steamcmd boolean NOT NULL DEFAULT false;
CREATE TABLE gc.workshop_runs (
    id uuid PRIMARY KEY,
    session_id uuid NOT NULL,
    requested_by uuid NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    publish boolean NOT NULL,
    state text NOT NULL DEFAULT 'requested' CHECK (state IN ('requested','running','complete','failed')),
    detail text NOT NULL DEFAULT 'Waiting for the publisher.'
);
CREATE UNIQUE INDEX workshop_single_run ON gc.workshop_runs ((true)) WHERE state IN ('requested','running');
ALTER TABLE gc.workshop_releases ADD COLUMN run_id uuid REFERENCES gc.workshop_runs(id),
    ADD COLUMN confirmed_by uuid;
CREATE INDEX workshop_run_items ON gc.workshop_releases(run_id) WHERE run_id IS NOT NULL;
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT,INSERT ON gc.workshop_runs TO gc_web;
    END IF;
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT SELECT,UPDATE ON gc.workshop_runs TO gc_worker;
    END IF;
END $$;
