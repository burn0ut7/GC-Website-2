CREATE TABLE gc.launch_packs (
    id uuid PRIMARY KEY,
    label text NOT NULL,
    mod_ids text[] NOT NULL,
    creator uuid NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX launch_packs_label ON gc.launch_packs(lower(label));

-- Restrict the web editor to existing manual profiles, including after an update.
CREATE VIEW gc.editable_game_modes AS
    SELECT id,name,description,tags,max_players,metadata,source_hash,updated_at,scenario_guid,scenario_path
    FROM gc.catalog_missions
    WHERE repository='local/manual' AND jsonb_typeof(metadata->'data'->'profile')='object'
    WITH LOCAL CHECK OPTION;
