-- Resolve at display time: the stats or join event can arrive after the admin event.
CREATE INDEX mission_player_name_lookup ON gc.mission_players(server_id,identity);
CREATE INDEX session_actor_name_lookup ON gc.session_events(server_id,mission_id,actor,sequence DESC)
    WHERE event_type <> 'admin' AND actor <> '';
CREATE INDEX session_target_name_lookup ON gc.session_events(server_id,mission_id,target,sequence DESC)
    WHERE event_type <> 'admin' AND target <> '';

CREATE FUNCTION gc.named_admin_event(server uuid, mission uuid, event jsonb) RETURNS jsonb
LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    identity_key text := nullif(event->>'target','');
    recorded_name text := nullif(btrim(event->>'targetName'),'');
    context text := split_part(event->>'detail',' | ',2);
    player_name text;
BEGIN
    IF identity_key IS NULL AND (recorded_name IS NOT NULL OR split_part(event->>'detail',' | ',1) NOT IN
        ('player-kick','player-ban','player-unban','slot-assign','faction-unlock','spectator-follow','voice-channel',
         'voice-priority','voice-mute','teleport','teleport-result','unstuck','unstuck-result')) THEN
        RETURN event;
    END IF;
    IF identity_key IS NULL THEN
        identity_key := substring(context FROM '^(?:player|from)=-?[0-9]+ identity=([0-9a-fA-F-]{36})(?: |$)');
    END IF;
    IF identity_key IS NULL OR identity_key = '00000000-0000-0000-0000-000000000000' THEN
        RETURN event;
    END IF;
    IF recorded_name IS NOT NULL AND recorded_name <> identity_key THEN
        RETURN event;
    END IF;

    SELECT p.name INTO player_name FROM gc.mission_players p
    WHERE p.server_id=server AND p.mission_id=mission AND p.identity=identity_key
        AND btrim(p.name) <> '' AND p.name <> identity_key;

    IF player_name IS NULL THEN
        SELECT n.name INTO player_name FROM (
            SELECT e.sequence,e.detail::jsonb->>'actorName' AS name FROM gc.session_events e
            WHERE e.server_id=server AND e.mission_id=mission AND e.actor=identity_key AND e.actor<>'' AND e.event_type<>'admin'
            UNION ALL
            SELECT e.sequence,e.detail::jsonb->>'targetName' FROM gc.session_events e
            WHERE e.server_id=server AND e.mission_id=mission AND e.target=identity_key AND e.target<>'' AND e.event_type<>'admin'
        ) n WHERE btrim(n.name)<>'' AND n.name<>identity_key ORDER BY n.sequence DESC LIMIT 1;
    END IF;
    IF player_name IS NULL THEN
        SELECT p.name INTO player_name FROM gc.mission_players p JOIN gc.mission_batches b
            ON (b.server_id,b.mission_id,b.revision)=(p.server_id,p.mission_id,p.revision) AND b.stream='stats'
        WHERE p.server_id=server AND p.identity=identity_key AND btrim(p.name)<>'' AND p.name<>identity_key
        ORDER BY b.started_at DESC,p.mission_id LIMIT 1;
    END IF;
    RETURN event || jsonb_build_object('target',identity_key,'targetName',coalesce(player_name,identity_key));
END $$;
