CREATE TABLE gc.workshop_dispatch (
    singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
    session_id uuid NOT NULL UNIQUE,
    created_at timestamptz NOT NULL DEFAULT now(),
    started_at timestamptz,
    connected boolean NOT NULL DEFAULT false,
    publish boolean NOT NULL,
    steam_user text NOT NULL DEFAULT '' CHECK (steam_user='' OR steam_user ~ '^[a-zA-Z0-9_]{2,64}$')
);
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT INSERT ON gc.workshop_dispatch TO gc_web;
        GRANT SELECT(singleton,session_id) ON gc.workshop_dispatch TO gc_web;
    END IF;
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT SELECT,UPDATE,DELETE ON gc.workshop_dispatch TO gc_worker;
    END IF;
END $$;
