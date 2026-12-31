-- One public response, replaced atomically. No account, launch or inventory data.
CREATE TABLE gc.catalog_browse_cache (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    format integer NOT NULL,
    revision text NOT NULL,
    built_at timestamptz NOT NULL,
    body bytea NOT NULL,
    media jsonb NOT NULL
);
