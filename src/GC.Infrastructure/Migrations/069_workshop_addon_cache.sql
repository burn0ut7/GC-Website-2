-- Public Workshop metadata only. Mission roots and server inventory remain authoritative.
CREATE TABLE gc.workshop_addon_cache (
    addon_id text PRIMARY KEY CHECK (addon_id ~ '^[0-9A-F]{16}$'),
    checked_at timestamptz NOT NULL,
    mods jsonb NOT NULL CHECK (jsonb_typeof(mods) = 'array' AND jsonb_array_length(mods) > 0)
);
