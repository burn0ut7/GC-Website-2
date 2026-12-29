-- Presence is observed independently of source imports and player sessions.
-- A baseline does not establish a historical installation date.
CREATE TABLE gc.server_mission_inventory (
    server_id uuid NOT NULL,
    addon_id text NOT NULL CHECK (addon_id ~ '^[0-9A-F]{16}$'),
    scenario_guid text NOT NULL CHECK (scenario_guid ~ '^[0-9A-F]{16}$'),
    scenario_path text NOT NULL,
    baseline boolean NOT NULL,
    replaced_id boolean NOT NULL,
    first_seen_at timestamptz NOT NULL DEFAULT now(),
    returned_at timestamptz,
    present boolean NOT NULL DEFAULT true,
    PRIMARY KEY(server_id,addon_id,scenario_guid)
);
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT,INSERT,UPDATE(scenario_path,returned_at,present) ON gc.server_mission_inventory TO gc_web;
    END IF;
END $$;
