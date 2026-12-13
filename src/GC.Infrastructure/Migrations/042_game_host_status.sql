-- One local dedicated server, sampled independently of mission capture.
CREATE TABLE gc.game_host_status (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    checked_at timestamptz NOT NULL,
    process_started_at timestamptz,
    server_id uuid
);
CREATE INDEX history_presence ON gc.mission_batches(server_id,started_at DESC,revision DESC)
    WHERE stream='history';
