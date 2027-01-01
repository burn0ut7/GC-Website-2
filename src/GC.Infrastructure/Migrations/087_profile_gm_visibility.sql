-- Keep the same focused Lobby and Discord policy for the profile tab and the log.
-- Rebuild this partial index if the visibility functions change.
CREATE FUNCTION gc.profile_gm_event(event jsonb) RETURNS boolean
LANGUAGE plpgsql IMMUTABLE PARALLEL SAFE STRICT AS $$
DECLARE
    action text := split_part(event->>'detail',' | ',1);
BEGIN
    RETURN action ~ '^[a-z][a-z0-9-]{0,63}$'
        AND action NOT IN ('auto-admin','linked-auto-admin','slot-self-select','jip')
        AND action NOT LIKE 'chat-%'
        AND (action LIKE 'gm-%' OR action='game-master' OR gc.visible_admin_event(event));
END;
$$;

CREATE INDEX session_gm_by_actor ON gc.session_events(lower(actor))
    WHERE event_type='admin' AND actor<>'' AND gc.profile_gm_event(detail::jsonb);
DROP INDEX gc.session_admin_by_actor;
