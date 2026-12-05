-- The Discord feed publishes confirmed changes. The session log retains all results.
CREATE FUNCTION gc.discord_game_action_applied(action text, target text, outcome text) RETURNS boolean
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT CASE
        WHEN lower(outcome) ~ '^(rejected|failed|admin login required|an active admin login is required)' THEN false
        WHEN lower(outcome) IN ('applied','completed','succeeded') THEN true
        ELSE gc.legacy_admin_visible(action,target,outcome)
    END
$$;
UPDATE gc.admin_action_posts SET feed_visible=false
WHERE origin='Game' AND feed_visible AND NOT gc.discord_game_action_applied(action,target,outcome);

CREATE OR REPLACE FUNCTION gc.set_admin_post_visibility() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.feed_visible := coalesce(NEW.feed_visible,gc.default_admin_post_visibility(NEW.origin,NEW.action,NEW.target,NEW.outcome))
        AND (NEW.origin<>'Game' OR gc.discord_game_action_applied(NEW.action,NEW.target,NEW.outcome));
    RETURN NEW;
END $$;
