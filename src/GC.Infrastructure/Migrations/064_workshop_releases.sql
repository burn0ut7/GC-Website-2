CREATE TABLE gc.workshop_releases (
    id uuid PRIMARY KEY,
    mod text NOT NULL CHECK(mod IN ('Core','Lobby','Units','Missions','Workshop')),
    requested_by uuid NOT NULL,
    approved_by uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    state text NOT NULL DEFAULT 'requested' CHECK(state IN
      ('requested','comparing','draft','current','queued','packing','uploading','verify','published','failed','cancelled')),
    revision text CHECK(revision ~ '^[a-f0-9]{40}$'),
    baseline text CHECK(baseline ~ '^[a-f0-9]{40}$'),
    estimated boolean NOT NULL DEFAULT false,
    version text,
    notes text NOT NULL DEFAULT '',
    detail text NOT NULL DEFAULT '',
    session_id uuid,
    dry_run boolean NOT NULL DEFAULT true
);
CREATE INDEX workshop_history ON gc.workshop_releases(mod,created_at DESC);
CREATE UNIQUE INDEX workshop_active ON gc.workshop_releases(mod)
    WHERE state IN ('requested','comparing','draft','queued','packing','uploading','verify');
CREATE TABLE gc.workshop_publisher (
    singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
    session_id uuid NOT NULL,
    seen_at timestamptz NOT NULL,
    enabled boolean NOT NULL
);
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT,INSERT,UPDATE ON gc.workshop_releases TO gc_web;
        GRANT SELECT ON gc.workshop_publisher TO gc_web;
    END IF;
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT SELECT,UPDATE ON gc.workshop_releases TO gc_worker;
        GRANT SELECT,INSERT,UPDATE ON gc.workshop_publisher TO gc_worker;
    END IF;
END $$;
