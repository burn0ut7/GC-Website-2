-- Older Lobby producers encode action, context and result in the detail string.
-- Newer producers can classify their own events without changing the audit payload.
CREATE FUNCTION gc.legacy_admin_visible(action text, context text, outcome text) RETURNS boolean
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT CASE
        WHEN action NOT IN ('gm-take-control','player-kick','player-ban','player-unban','player-warn','gear-spawn',
            'gear-create-crate','vehicle-spawn','teleport','teleport-result','unstuck','unstuck-result','teleport-group',
            'teleport-group-result','heal','control-freeze','control-unfreeze','clothing-lock','clothing-allow',
            'voice-mute','voice-priority','faction-unlock','faction-rules','advance-phase','apply-parameters',
            'mission-ending','mission-launch','mission-freeze','telemetry','editor-playable','slot-make-playable',
            'slot-create','slot-assign','slot-lock','slot-group-lock','slot-faction-lock','slot-all-lock','slot-unlock',
            'slot-group-unlock','slot-faction-unlock','slot-all-unlock','slot-free','slot-remove','slot-respawn-original',
            'slot-respawn-current','slot-force-entry','slot-heal-respawn','slot-reservation','slot-scope-purge',
            'lottery-start','boundary-enable','boundary-disable','boundary-end','boundary-extend','boundary-panic',
            'boundary-ending-set','boundary-ending-extend','boundary-ending-cancel','boundary-ending-force',
            'boundary-announce-start','boundary-announce-stop','map-plan') THEN false
        WHEN action='mission-freeze' AND (context='configure' OR context LIKE 'configure %') THEN false
        WHEN action='slot-reservation' AND context LIKE 'export%' THEN false
        WHEN action='map-plan' AND context NOT IN ('load','clear') THEN false
        WHEN lower(outcome) IN ('rejected-not-logged-in','rejected-admin-session','rejected-not-authenticated',
            'an active admin login is required.','admin login required.','rejected: not authenticated',
            'rejected: administrator access required.') THEN true
        WHEN action='gm-take-control' THEN outcome='applied'
        WHEN action='player-kick' THEN outcome='dispatched-player-kick'
        WHEN action='player-warn' THEN outcome='Warning dispatched.'
        WHEN action='vehicle-spawn' THEN outcome='#GC-Vehicle_Spawned'
        WHEN action='teleport-group-result' THEN outcome ~ '^Teleported [1-9][0-9]* player'
        WHEN action='teleport-result' THEN context NOT LIKE 'scope=%' AND outcome='Player teleported to the destination.'
        WHEN action='unstuck-result' THEN outcome='Player moved to nearby clear ground.'
        WHEN action='heal' THEN outcome ~* '(healed|respawned|repaired) [1-9][0-9]* '
        WHEN action IN ('control-freeze','control-unfreeze','clothing-lock','clothing-allow') THEN outcome ~* ' for [1-9][0-9]* '
        WHEN action='slot-reservation' THEN outcome='Reservation cleared.' OR outcome LIKE 'Slot reserved.%' OR outcome ~* 'cleared [1-9][0-9]* '
        WHEN action='gear-spawn' THEN outcome LIKE 'completed: %'
        WHEN action='gear-create-crate' THEN outcome='completed'
        WHEN action='lottery-start' THEN outcome='started'
        WHEN action='map-plan' THEN outcome LIKE 'Plan loaded.%' OR outcome LIKE 'Shared map cleared.%'
        WHEN action='mission-ending' THEN outcome LIKE 'Mission ending scheduled: %'
        WHEN action LIKE 'boundary-%' THEN lower(outcome) ~ ' applied[.]$|: added |^(stopped all boundaries:|mission ending cancelled[.]|mission ended[.]$|mission ending timer updated[.]$|announcement started for |announcement timer stopped[.]$)'
        WHEN action='telemetry' THEN outcome='accepted'
        WHEN action='mission-launch' THEN outcome='website-launch-accepted'
        WHEN action='slot-scope-purge' THEN outcome LIKE 'applied %' OR outcome LIKE 'failed-purge %'
        ELSE outcome IN ('applied','succeeded') OR outcome LIKE 'applied %'
    END
$$;

CREATE FUNCTION gc.visible_admin_event(event jsonb) RETURNS boolean
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT CASE WHEN jsonb_typeof(event->'adminVisible')='boolean' THEN (event->>'adminVisible')::boolean
        ELSE coalesce(gc.legacy_admin_visible(split_part(event->>'detail',' | ',1),split_part(event->>'detail',' | ',2),split_part(event->>'detail',' | ',-1)),false) END
$$;

ALTER TABLE gc.admin_action_posts ADD COLUMN feed_visible boolean, ADD COLUMN display_summary text;

CREATE FUNCTION gc.default_admin_post_visibility(origin text,action text,target text,outcome text) RETURNS boolean
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT CASE WHEN origin='Game' THEN gc.legacy_admin_visible(action,target,outcome)
        ELSE action IN ('Requested mission launch','Requested website restart','Deleted session','Added player ban','Added player warning','Created audit channel')
            OR action LIKE 'Account %' OR action LIKE 'Removed % dataset' END
$$;

UPDATE gc.admin_action_posts SET feed_visible=gc.default_admin_post_visibility(origin,action,target,outcome);
ALTER TABLE gc.admin_action_posts ALTER COLUMN feed_visible SET NOT NULL;
CREATE FUNCTION gc.set_admin_post_visibility() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.feed_visible := coalesce(NEW.feed_visible,gc.default_admin_post_visibility(NEW.origin,NEW.action,NEW.target,NEW.outcome));
    RETURN NEW;
END $$;
CREATE TRIGGER default_admin_post_visibility BEFORE INSERT ON gc.admin_action_posts
    FOR EACH ROW EXECUTE FUNCTION gc.set_admin_post_visibility();

DROP INDEX gc.admin_action_delivery;
CREATE INDEX admin_action_delivery ON gc.admin_action_posts(next_attempt,occurred_at) WHERE message_id IS NULL AND feed_visible;
