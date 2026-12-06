CREATE TABLE gc.session_edits (
    server_id uuid NOT NULL,
    mission_id uuid NOT NULL,
    fields jsonb NOT NULL,
    edited_by uuid NOT NULL,
    edited_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (server_id, mission_id)
);
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE ON gc.session_edits TO gc_web;
    END IF;
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT SELECT ON gc.session_edits TO gc_worker;
    END IF;
END $$;
