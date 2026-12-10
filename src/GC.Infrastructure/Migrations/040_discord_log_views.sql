CREATE OR REPLACE FUNCTION gc.set_admin_post_visibility() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.feed_visible := coalesce(NEW.feed_visible,gc.default_admin_post_visibility(NEW.origin,NEW.action,NEW.target,NEW.outcome))
        AND (NEW.origin <> 'Game' OR (NEW.action = 'session-log' AND NEW.outcome = 'view opened')
            OR gc.discord_game_action_applied(NEW.action,NEW.target,NEW.outcome));
    RETURN NEW;
END $$;
