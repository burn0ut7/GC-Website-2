ALTER TABLE gc.mission_launch_requests
    ADD COLUMN aar_day date,
    ADD COLUMN aar_status text CHECK (aar_status IN ('pending','posted','failed')),
    ADD COLUMN aar_thread text,
    ADD COLUMN aar_channel text,
    ADD COLUMN aar_message text,
    ADD COLUMN aar_attempts integer NOT NULL DEFAULT 0,
    ADD COLUMN aar_next_attempt timestamptz NOT NULL DEFAULT now();

CREATE INDEX launch_aar_pending ON gc.mission_launch_requests(requested_at)
    WHERE aar_status='pending' AND status='completed';
