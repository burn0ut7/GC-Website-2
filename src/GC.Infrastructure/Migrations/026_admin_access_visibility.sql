-- Older Lobby builds recorded role grants and access without marking them for the focused view.
CREATE OR REPLACE FUNCTION gc.visible_admin_event(event jsonb) RETURNS boolean
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT CASE
        WHEN action IN ('admin-tools','session-log') AND outcome='view opened' THEN true
        WHEN action IN ('auto-admin','linked-auto-admin') AND outcome='accepted' THEN true
        WHEN action='game-master' AND outcome='dispatched' THEN true
        WHEN jsonb_typeof(event->'adminVisible')='boolean' THEN (event->>'adminVisible')::boolean
        ELSE coalesce(gc.legacy_admin_visible(action,context,outcome),false)
    END FROM (SELECT split_part(event->>'detail',' | ',1) AS action,
        split_part(event->>'detail',' | ',2) AS context,split_part(event->>'detail',' | ',-1) AS outcome) AS fields
$$;

CREATE OR REPLACE FUNCTION gc.discord_game_action_applied(action text, target text, outcome text) RETURNS boolean
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT CASE
        WHEN action IN ('admin-tools','session-log','admin-session-report','admin-view') THEN false
        WHEN action='game-master' AND outcome='dispatched' THEN false
        WHEN action IN ('auto-admin','linked-auto-admin') THEN outcome='accepted'
        WHEN lower(outcome) ~ '^(rejected|failed|admin login required|an active admin login is required)' THEN false
        WHEN lower(outcome) IN ('applied','completed','succeeded') THEN true
        ELSE gc.legacy_admin_visible(action,target,outcome)
    END
$$;
