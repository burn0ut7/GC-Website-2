CREATE TABLE gc.admin_action_posts (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    source_key text UNIQUE,
    occurred_at timestamptz NOT NULL DEFAULT now(),
    origin text NOT NULL,
    actor text NOT NULL,
    action text NOT NULL,
    target text NOT NULL,
    outcome text NOT NULL DEFAULT 'Applied',
    message_id text,
    next_attempt timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX admin_action_delivery ON gc.admin_action_posts(next_attempt,occurred_at) WHERE message_id IS NULL;

CREATE TABLE gc.admin_action_channel (
    guild text PRIMARY KEY,
    channel text NOT NULL
);

CREATE FUNCTION gc.audit_account_name(account uuid) RETURNS text
LANGUAGE sql STABLE AS $$
    SELECT coalesce((SELECT display_name FROM gc.account_preferences WHERE user_id=account), gc.member_name(account))
$$;

CREATE FUNCTION gc.queue_website_admin_post() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    who text;
    what text;
    subject text;
BEGIN
    CASE TG_TABLE_NAME
    WHEN 'account_moderation_log' THEN
        who := gc.audit_account_name(NEW.actor);
        what := 'Account ' || NEW.action;
        subject := gc.audit_account_name(NEW.target);
    WHEN 'player_records' THEN
        who := NEW.author_name;
        what := 'Added player ' || NEW.kind;
        SELECT name INTO subject FROM gc.mission_players WHERE identity=NEW.identity ORDER BY revision DESC LIMIT 1;
    WHEN 'deleted_sessions' THEN
        who := gc.audit_account_name(NEW.deleted_by);
        what := 'Deleted session';
        subject := NEW.mission_id::text;
    WHEN 'mission_launch_requests' THEN
        who := gc.audit_account_name(substring(NEW.requester_identity FROM 9)::uuid);
        what := 'Requested mission launch';
        SELECT name INTO subject FROM gc.catalog_missions WHERE id=NEW.catalog_id;
    END CASE;
    INSERT INTO gc.admin_action_posts(origin,actor,action,target)
        VALUES ('Website',who,what,coalesce(subject,'Unknown target'));
    RETURN NEW;
END $$;

CREATE TRIGGER audit_moderation AFTER INSERT ON gc.account_moderation_log FOR EACH ROW EXECUTE FUNCTION gc.queue_website_admin_post();
CREATE TRIGGER audit_player_record AFTER INSERT ON gc.player_records FOR EACH ROW EXECUTE FUNCTION gc.queue_website_admin_post();
CREATE TRIGGER audit_session_delete AFTER INSERT ON gc.deleted_sessions FOR EACH ROW EXECUTE FUNCTION gc.queue_website_admin_post();
CREATE TRIGGER audit_launch AFTER INSERT ON gc.mission_launch_requests FOR EACH ROW
    WHEN (NEW.requester_identity ~ '^website:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$') EXECUTE FUNCTION gc.queue_website_admin_post();
