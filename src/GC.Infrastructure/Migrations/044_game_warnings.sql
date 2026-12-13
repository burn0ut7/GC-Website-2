-- Imports and pre-existing receipts must never generate moderation notices.
ALTER TABLE gc.ingest_receipts ADD COLUMN from_game_server boolean NOT NULL DEFAULT false;
ALTER TABLE gc.game_identity_observations ADD COLUMN from_game_server boolean NOT NULL DEFAULT false;
-- A warning has its own delivery receipt, independent of the general admin log.
ALTER TABLE gc.admin_action_posts
    ADD COLUMN warning_due timestamptz,
    ADD COLUMN warning_queued_at timestamptz,
    ADD COLUMN warning_message_id text;
CREATE INDEX pending_game_warnings ON gc.admin_action_posts(warning_due)
    WHERE warning_due IS NOT NULL;
