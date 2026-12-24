-- Keep file cleanup restartable without granting the worker DELETE on mission receipts.
CREATE TABLE gc.expired_replay_files (
    server_id uuid NOT NULL,
    recording_id uuid NOT NULL,
    revision integer NOT NULL CHECK (revision >= 0),
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9A-F]{64}$'),
    remove_after timestamptz NOT NULL DEFAULT now() + interval '1 hour',
    PRIMARY KEY (server_id, recording_id, revision)
);
CREATE INDEX expired_replay_due ON gc.expired_replay_files(remove_after);

CREATE FUNCTION gc.expire_replays() RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE
    removed bigint;
BEGIN
    -- Age whole recordings by the newest receipt, including interrupted recordings.
    -- Leave unresolved deliveries intact. Never use the client clock for deletion.
    WITH candidates AS (
        SELECT server_id,recording_id FROM gc.ingest_receipts
        WHERE stream='telemetry'
        GROUP BY server_id,recording_id
        HAVING max(received_at) <= now() - interval '1440 hours'
            AND bool_and(status='projected')
        ORDER BY max(received_at) LIMIT 16
    ), retired AS (
        DELETE FROM gc.ingest_receipts r USING candidates c
        WHERE r.stream='telemetry' AND r.server_id=c.server_id AND r.recording_id=c.recording_id
        RETURNING r.server_id,r.recording_id,r.revision,r.sha256
    ), unlisted AS (
        DELETE FROM gc.telemetry_batches b USING retired r
        WHERE b.server_id=r.server_id AND b.recording_id=r.recording_id AND b.revision=r.revision
    )
    INSERT INTO gc.expired_replay_files(server_id,recording_id,revision,sha256)
        SELECT server_id,recording_id,revision,sha256 FROM retired;
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END $$;
REVOKE ALL ON FUNCTION gc.expire_replays() FROM PUBLIC;
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT EXECUTE ON FUNCTION gc.expire_replays() TO gc_worker;
        GRANT SELECT, DELETE, UPDATE(remove_after) ON gc.expired_replay_files TO gc_worker;
    END IF;
END $$;
