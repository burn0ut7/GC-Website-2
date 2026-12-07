CREATE TABLE gc.community_events (
    id uuid PRIMARY KEY,
    title varchar(120) NOT NULL CHECK (length(trim(title)) > 0),
    kind varchar(48) NOT NULL CHECK (length(trim(kind)) > 0),
    starts_at timestamptz NOT NULL,
    ends_at timestamptz NOT NULL CHECK (ends_at > starts_at),
    revision integer NOT NULL DEFAULT 1
);
CREATE INDEX community_events_schedule ON gc.community_events (starts_at, id);
