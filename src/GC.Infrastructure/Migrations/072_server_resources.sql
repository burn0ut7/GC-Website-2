-- Process metrics have a different cadence from engine telemetry. Keep them
-- independent so missing frame information is never filled with synthetic zeros.
CREATE TABLE gc.server_resource_samples (
    server_id uuid NOT NULL,
    process_started_at timestamptz NOT NULL,
    measured_at timestamptz NOT NULL,
    cpu_percent real CHECK (cpu_percent BETWEEN 0 AND 100),
    working_set_bytes bigint NOT NULL CHECK (working_set_bytes>=0),
    players integer CHECK (players>=0),
    PRIMARY KEY (server_id,measured_at,process_started_at)
);
CREATE INDEX resource_retention ON gc.server_resource_samples(measured_at);
ALTER TABLE gc.game_host_status ADD COLUMN sampling jsonb;
-- The review queue should never have to scan all successful telemetry deliveries.
CREATE INDEX admin_ingest_issues ON gc.ingest_receipts(received_at DESC)
    WHERE status IN ('failed','rejected');
