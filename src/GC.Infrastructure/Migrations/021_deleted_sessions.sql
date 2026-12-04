CREATE TABLE gc.deleted_sessions (
    server_id uuid NOT NULL,
    mission_id uuid NOT NULL,
    deleted_by uuid NOT NULL,
    deleted_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (server_id, mission_id)
);
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT, INSERT ON gc.deleted_sessions TO gc_web;
    END IF;
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT SELECT ON gc.deleted_sessions TO gc_worker;
    END IF;
END $$;
