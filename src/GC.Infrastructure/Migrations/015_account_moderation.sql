ALTER TABLE gc.users
    ADD COLUMN moderation_state text NOT NULL DEFAULT 'active'
        CHECK (moderation_state IN ('active','hidden','banned','removed')),
    ADD COLUMN session_version bigint NOT NULL DEFAULT 0;

CREATE COLLATION gc.display_name_match (provider = icu, locale = 'und-u-ks-level1', deterministic = false);

CREATE FUNCTION gc.member_name(id uuid) RETURNS text LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT 'Member #' || replace(id::text, '-', '')
$$;

CREATE FUNCTION gc.valid_display_name(n text, id uuid) RETURNS boolean LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT n = gc.member_name(id) OR char_length(n) BETWEEN 1 AND 40
       AND n COLLATE "C" ~ '^[A-Za-z0-9À-ÖØ-öø-ɏ]+([ ._''-][A-Za-z0-9À-ÖØ-öø-ɏ]+)*$'
$$;

-- Prefer an existing website name, then the Discord name. Resolve collisions in
-- signup order, giving explicit website names priority over imported names.
WITH candidates AS (
    SELECT u.id, u.created_at, p.display_name AS custom,
           normalize(trim(d.display_name)) AS discord
    FROM gc.users u LEFT JOIN gc.account_preferences p ON p.user_id=u.id
    LEFT JOIN gc.external_identities d ON d.user_id=u.id AND d.provider='discord'
), names AS (
    SELECT *, CASE WHEN gc.valid_display_name(normalize(trim(custom)),id) THEN normalize(trim(custom))
                   WHEN gc.valid_display_name(discord,id) THEN discord ELSE gc.member_name(id) END AS name
    FROM candidates
), ranked AS (
    SELECT *, row_number() OVER (PARTITION BY name COLLATE gc.display_name_match
        ORDER BY (gc.valid_display_name(normalize(trim(custom)),id) IS TRUE) DESC, created_at,id) AS rank
    FROM names
)
INSERT INTO gc.account_preferences(user_id,display_name)
SELECT id, CASE WHEN rank=1 THEN name ELSE gc.member_name(id) END FROM ranked
ON CONFLICT(user_id) DO UPDATE SET display_name=excluded.display_name;

ALTER TABLE gc.account_preferences ALTER COLUMN display_name DROP DEFAULT,
    ADD CONSTRAINT valid_display_name CHECK (gc.valid_display_name(display_name,user_id));
CREATE UNIQUE INDEX unique_display_name ON gc.account_preferences (display_name COLLATE gc.display_name_match);

CREATE TABLE gc.account_moderation_log (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    actor uuid NOT NULL REFERENCES gc.users(id),
    target uuid NOT NULL REFERENCES gc.users(id),
    action text NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT now()
);
