CREATE TABLE gc.player_records (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    identity text NOT NULL,
    author uuid NOT NULL REFERENCES gc.users(id),
    author_name text NOT NULL,
    kind text NOT NULL CHECK (kind IN ('warning','ban','note')),
    admin_only boolean NOT NULL CHECK (NOT admin_only OR kind='note'),
    message text NOT NULL CHECK (length(trim(message)) BETWEEN 1 AND 2000),
    created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX player_records_history ON gc.player_records(identity,id DESC);
