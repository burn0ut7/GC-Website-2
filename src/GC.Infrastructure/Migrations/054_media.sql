-- The website pins only its dedicated Discord resources. Never import pre-setup history.
CREATE TABLE gc.media_spaces (
    guild_id text PRIMARY KEY,
    role_id text NOT NULL,
    -- Persist each successful setup step. The importer only sees complete pairs.
    channel_id text,
    alerts_id text,
    after_message text NOT NULL,
    CHECK (channel_id <> alerts_id AND guild_id <> role_id)
);

-- A creator can post before their first website login. Resolve the verified link
-- at read time, without creating a website account or exposing Discord IDs.
CREATE TABLE gc.media_creators (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    guild_id text NOT NULL REFERENCES gc.media_spaces,
    discord_id text NOT NULL,
    display_name text NOT NULL,
    UNIQUE (guild_id, discord_id)
);

CREATE TABLE gc.media_channels (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    creator_id uuid NOT NULL REFERENCES gc.media_creators,
    provider text NOT NULL CHECK (provider IN ('youtube','twitch')),
    channel_key text NOT NULL,
    label text NOT NULL,
    alerts_enabled boolean NOT NULL DEFAULT true,
    linked_at timestamptz NOT NULL DEFAULT now(),
    next_check timestamptz NOT NULL DEFAULT now(),
    checked_at timestamptz,
    failure text,
    disconnected_at timestamptz
);
CREATE UNIQUE INDEX media_creator_provider ON gc.media_channels(creator_id,provider) WHERE disconnected_at IS NULL;
CREATE UNIQUE INDEX media_provider_key ON gc.media_channels(provider,channel_key) WHERE disconnected_at IS NULL;
CREATE INDEX media_due ON gc.media_channels(next_check) WHERE disconnected_at IS NULL;

CREATE TABLE gc.media_posts (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    creator_id uuid REFERENCES gc.media_creators,
    channel_id uuid REFERENCES gc.media_channels,
    provider text NOT NULL CHECK (provider IN ('discord','youtube','twitch','site')),
    remote_id text NOT NULL,
    message_id text,
    kind text NOT NULL CHECK (kind IN ('photo','video','live')),
    title text NOT NULL,
    published_at timestamptz NOT NULL,
    mission_id uuid REFERENCES gc.catalog_missions ON DELETE SET NULL,
    verified_at timestamptz NOT NULL DEFAULT now(),
    ended_at timestamptz,
    removed_at timestamptz,
    announce_at timestamptz,
    alert_id text,
    CHECK ((provider='discord') = (message_id IS NOT NULL)),
    CHECK ((provider='site') = (creator_id IS NULL)),
    CHECK ((provider IN ('youtube','twitch')) = (channel_id IS NOT NULL)),
    UNIQUE (provider, remote_id)
);
CREATE INDEX media_gallery_order ON gc.media_posts((kind='live') DESC,published_at DESC,id DESC) WHERE removed_at IS NULL;
CREATE INDEX media_mission ON gc.media_posts(mission_id,published_at DESC) WHERE removed_at IS NULL;
CREATE INDEX media_by_creator ON gc.media_posts(creator_id,published_at DESC) WHERE removed_at IS NULL;
CREATE INDEX media_message ON gc.media_posts(message_id) WHERE message_id IS NOT NULL;
CREATE INDEX media_alerts ON gc.media_posts(announce_at) WHERE announce_at IS NOT NULL;
CREATE INDEX media_refresh ON gc.media_posts(verified_at) WHERE removed_at IS NULL;
CREATE INDEX media_channel_refresh ON gc.media_posts(channel_id,verified_at) WHERE removed_at IS NULL AND kind='video';

CREATE VIEW gc.media_gallery AS
    SELECT p.*,c.guild_id,c.discord_id,
        coalesce(a.display_name,c.display_name,'Global Conflicts') AS creator,
        m.name AS mission,ch.label AS channel
    FROM gc.media_posts p
    LEFT JOIN gc.media_creators c ON c.id=p.creator_id
    LEFT JOIN gc.external_identities d ON d.provider='discord' AND d.subject=c.discord_id
    LEFT JOIN gc.users u ON u.id=d.user_id
    LEFT JOIN gc.account_preferences a ON a.user_id=u.id
    LEFT JOIN gc.catalog_missions m ON m.id=p.mission_id AND m.listed
    LEFT JOIN gc.media_channels ch ON ch.id=p.channel_id
    WHERE p.removed_at IS NULL AND p.ended_at IS NULL
        AND (u.id IS NULL OR u.moderation_state='active')
        AND (p.kind<>'live' OR (p.verified_at>now()-interval '10 minutes' AND ch.disconnected_at IS NULL));

-- Public originals already featured by the website. No invented upload dates or player credits.
INSERT INTO gc.media_posts(provider,remote_id,kind,title,published_at) VALUES
    ('site','community','photo','Convoy under fire','epoch'),
    ('site','squad','photo','Moving in pairs','epoch'),
    ('site','_SW1tEkcfRU','video','How to join and play Arma Reforger','epoch');

CREATE TABLE gc.media_actions (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    actor uuid NOT NULL REFERENCES gc.users,
    target uuid NOT NULL,
    action text NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT now()
);

-- A Discord outage must never delay hiding a moderated post on the website.
CREATE TABLE gc.media_deletions (
    channel_id text NOT NULL,
    message_id text NOT NULL,
    retry_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (channel_id,message_id)
);
