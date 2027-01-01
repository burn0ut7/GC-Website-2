-- Preserve the existing account and Steam uniqueness constraints across all clients.
ALTER TABLE gc.mission_reviews
    ALTER COLUMN positive DROP NOT NULL,
    ADD COLUMN anonymous boolean NOT NULL DEFAULT false,
    ADD COLUMN revision uuid NOT NULL DEFAULT gen_random_uuid();

-- NULL positive reserves a withdrawn vote. Never reuse a named comment's public ID
-- for anonymous moderation, or expose the original timestamp on anonymous posts.
ALTER TABLE gc.mission_review_comments
    ADD COLUMN anonymous_id uuid NOT NULL UNIQUE DEFAULT gen_random_uuid(),
    ALTER COLUMN body DROP NOT NULL,
    ADD CONSTRAINT review_text_visible CHECK (removed_at IS NOT NULL OR body IS NOT NULL);
