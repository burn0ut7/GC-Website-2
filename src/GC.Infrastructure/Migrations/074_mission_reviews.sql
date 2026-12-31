-- Permanent opinions belong to the mission, never to a launch, session or replay.
-- The website account survives Steam changes. The Steam key blocks transfers
-- to another account. A second catalogue import of the same scenario shares votes.
CREATE TABLE gc.mission_reviews (
    catalog_id uuid NOT NULL REFERENCES gc.catalog_missions(id),
    scenario_guid text,
    user_id uuid NOT NULL REFERENCES gc.users(id),
    steam_id text NOT NULL CHECK (steam_id ~ '^[0-9]{17}$'),
    positive boolean NOT NULL,
    source text NOT NULL CHECK (source IN ('website','discord','game')),
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (catalog_id, user_id),
    UNIQUE (catalog_id, steam_id),
    UNIQUE (scenario_guid, user_id),
    UNIQUE (scenario_guid, steam_id)
);
