-- A comment can be submitted with a thumb or added later. Withdrawing the
-- text never frees the vote or gives a second opportunity to publish.
CREATE TABLE gc.mission_review_comments (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    catalog_id uuid NOT NULL,
    user_id uuid NOT NULL,
    body text NOT NULL CHECK (length(trim(body)) BETWEEN 1 AND 300),
    source text NOT NULL CHECK (source IN ('website','discord','game')),
    created_at timestamptz NOT NULL DEFAULT now(),
    removed_at timestamptz,
    removed_by uuid REFERENCES gc.users(id),
    CHECK ((removed_at IS NULL) = (removed_by IS NULL)),
    UNIQUE(catalog_id,user_id),
    FOREIGN KEY(catalog_id,user_id) REFERENCES gc.mission_reviews(catalog_id,user_id)
);
CREATE INDEX mission_comments_order ON gc.mission_review_comments(catalog_id,created_at DESC,id)
    WHERE removed_at IS NULL;
