ALTER TABLE gc.mission_launch_requests
    ADD COLUMN aar_replay_enabled boolean NOT NULL DEFAULT false,
    ADD COLUMN aar_guild text,
    ADD COLUMN aar_capture_server uuid,
    ADD COLUMN aar_session uuid;
UPDATE gc.mission_launch_requests SET aar_replay_enabled=true WHERE status IN ('queued','running');
ALTER TABLE gc.mission_launch_requests ALTER COLUMN aar_replay_enabled SET DEFAULT true;
CREATE UNIQUE INDEX launch_aar_session ON gc.mission_launch_requests(aar_capture_server,aar_session) WHERE aar_session IS NOT NULL;
CREATE INDEX history_aar_start ON gc.mission_batches(server_id,started_at) WHERE stream='history' AND revision=0;
CREATE TABLE gc.aar_replay_posts (
    request_id uuid NOT NULL REFERENCES gc.mission_launch_requests(request_id),
    recording_id uuid NOT NULL,
    nonce uuid NOT NULL DEFAULT gen_random_uuid(),
    message_id text,
    first_upload_at timestamptz,
    attempts int NOT NULL DEFAULT 0,
    next_attempt timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY(request_id,recording_id)
);
