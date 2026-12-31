-- Retain numeric observations only. Engine logs can contain credentials, addresses and chat.
CREATE TABLE gc.server_performance (
    server_id uuid NOT NULL,
    process_started_at timestamptz NOT NULL,
    measured_at timestamptz NOT NULL,
    fps real NOT NULL CHECK (fps BETWEEN 0 AND 100000),
    average_ms real NOT NULL CHECK (average_ms BETWEEN 0 AND 600000),
    minimum_ms real NOT NULL CHECK (minimum_ms BETWEEN 0 AND 600000),
    maximum_ms real NOT NULL CHECK (maximum_ms BETWEEN minimum_ms AND 600000),
    memory_kb bigint CHECK (memory_kb >= 0),
    players integer CHECK (players >= 0),
    ai integer CHECK (ai >= 0),
    vehicles integer CHECK (vehicles >= 0),
    warnings integer NOT NULL CHECK (warnings >= 0),
    errors integer NOT NULL CHECK (errors >= 0),
    PRIMARY KEY (server_id, measured_at, process_started_at)
);
CREATE INDEX performance_retention ON gc.server_performance(measured_at);
CREATE INDEX admin_session_range ON gc.mission_batches(started_at DESC,server_id,mission_id);
CREATE INDEX admin_account_history ON gc.account_moderation_log(target,occurred_at DESC);
CREATE INDEX admin_media_history ON gc.media_actions(target,occurred_at DESC);
ALTER TABLE gc.account_moderation_log ADD COLUMN reason text CHECK (length(reason)<=500);
ALTER TABLE gc.media_actions ADD COLUMN reason text CHECK (length(reason)<=500);

-- A reversible moderation hold is distinct from source deletion. Keep the existing
-- gallery columns and rules so shares, files, creator pages and announcements agree.
ALTER TABLE gc.media_posts ADD COLUMN hidden_at timestamptz;
CREATE OR REPLACE VIEW gc.media_gallery AS
    SELECT p.id,p.creator_id,p.channel_id,p.provider,p.remote_id,p.message_id,p.kind,p.title,
        p.published_at,p.mission_id,p.verified_at,p.ended_at,p.removed_at,p.announce_at,p.alert_id,
        c.guild_id,c.discord_id,coalesce(a.display_name,c.display_name,'Global Conflicts') AS creator,
        m.name AS mission,ch.label AS channel
    FROM gc.media_posts p
    LEFT JOIN gc.media_creators c ON c.id=p.creator_id
    LEFT JOIN gc.external_identities d ON d.provider='discord' AND d.subject=c.discord_id
    LEFT JOIN gc.users u ON u.id=d.user_id
    LEFT JOIN gc.account_preferences a ON a.user_id=u.id
    LEFT JOIN gc.catalog_missions m ON m.id=p.mission_id AND m.listed
    LEFT JOIN gc.media_channels ch ON ch.id=p.channel_id
    WHERE p.removed_at IS NULL AND p.hidden_at IS NULL AND p.ended_at IS NULL
        AND (u.id IS NULL OR u.moderation_state='active')
        AND (p.kind<>'live' OR (p.verified_at>now()-interval '10 minutes' AND ch.disconnected_at IS NULL));
