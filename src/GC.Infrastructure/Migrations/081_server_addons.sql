ALTER TABLE gc.manual_packages ADD COLUMN build_number integer GENERATED ALWAYS AS IDENTITY;
CREATE TABLE gc.server_addon_state (
    singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
    installed uuid REFERENCES gc.manual_packages(id),
    target uuid REFERENCES gc.manual_packages(id),
    operation uuid,
    requested_by uuid,
    updated_at timestamptz NOT NULL DEFAULT now(),
    state text NOT NULL DEFAULT 'idle' CHECK(state IN ('idle','requested','applying','failed')),
    detail text NOT NULL DEFAULT '',
    backup uuid
);
INSERT INTO gc.server_addon_state DEFAULT VALUES;
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT,UPDATE ON gc.server_addon_state TO gc_web;
    END IF;
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT SELECT,UPDATE ON gc.server_addon_state TO gc_worker;
        GRANT USAGE ON SEQUENCE gc.manual_packages_build_number_seq TO gc_worker;
    END IF;
END $$;
