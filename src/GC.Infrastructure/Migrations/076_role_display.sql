-- Last observed names, ordering and colors for display during gateway warm-up.
-- Access checks never consult this table.
CREATE TABLE gc.discord_role_display (
    guild_id text PRIMARY KEY,
    roles jsonb NOT NULL CHECK (jsonb_typeof(roles)='array'),
    observed_at timestamptz NOT NULL
);
