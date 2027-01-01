-- Only derived observations and private archive metadata live in PostgreSQL.
-- Neither a replay nor a ZIP owns a mission or its disconnect records.
ALTER TABLE gc.game_host_status ADD COLUMN log_archive jsonb;
CREATE TABLE gc.server_log_sets (
    server_id uuid NOT NULL, log_id uuid NOT NULL,
    opened_at timestamptz NOT NULL, closed_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL, removed_at timestamptz,
    file_count integer NOT NULL, source_bytes bigint NOT NULL, zip_bytes bigint NOT NULL,
    sha256 bytea NOT NULL CHECK(octet_length(sha256)=32),
    console_lines integer NOT NULL, warnings integer NOT NULL, errors integer NOT NULL, crash_log boolean NOT NULL,
    PRIMARY KEY(server_id,log_id), UNIQUE(server_id,opened_at),
    CHECK(closed_at>=opened_at AND expires_at>closed_at),
    CHECK(file_count>0 AND source_bytes>=0 AND zip_bytes>0)
);
CREATE INDEX server_log_expiry ON gc.server_log_sets(expires_at) WHERE removed_at IS NULL;

CREATE TABLE gc.server_disconnects (
    server_id uuid NOT NULL,log_id uuid NOT NULL,line_number integer NOT NULL,
    observed_at timestamptz NOT NULL,player_name text,reason_group integer,reason_code integer,
    flagged boolean GENERATED ALWAYS AS
        (NOT coalesce(reason_group=1 AND reason_code IN (1,8),false)) STORED,
    PRIMARY KEY(server_id,log_id,line_number),
    FOREIGN KEY(server_id,log_id) REFERENCES gc.server_log_sets(server_id,log_id)
);
CREATE INDEX server_disconnect_time ON gc.server_disconnects(server_id,log_id,observed_at);

-- One log folder belongs to one process. It can span several mission histories.
-- Do not assign an overlapping or ambiguous launch to the nearest mission.
CREATE INDEX mission_log_start ON gc.mission_facts(server_id,coalesce(history_at,started_at));
CREATE VIEW gc.mission_log_links AS
WITH candidates AS (
    SELECT f.server_id,f.mission_id,l.log_id,f.moment,
        count(*) OVER(PARTITION BY f.server_id,f.mission_id) AS matches
    FROM gc.server_log_sets l CROSS JOIN LATERAL (
        SELECT server_id,mission_id,to_timestamp(coalesce(history_at,started_at)) AS moment
        FROM gc.mission_facts WHERE server_id=l.server_id
            AND coalesce(history_at,started_at) BETWEEN ceil(extract(epoch FROM l.opened_at))::bigint-1
                                                 AND floor(extract(epoch FROM l.closed_at))::bigint+1
        OFFSET 0
    ) f
), sections AS (
    SELECT server_id,mission_id,log_id,
        CASE WHEN lag(moment) OVER recording IS NOT NULL THEN moment END AS since,
        lead(moment) OVER recording AS until,
        count(*) OVER(PARTITION BY server_id,log_id) AS missions
    FROM candidates WHERE matches=1
    WINDOW recording AS (PARTITION BY server_id,log_id ORDER BY moment,mission_id)
)
SELECT s.*,l.opened_at,l.closed_at,l.expires_at,l.removed_at IS NULL AND l.expires_at>now() AS available,
    l.file_count,l.source_bytes,l.zip_bytes,l.console_lines,l.warnings,l.errors,l.crash_log AND s.until IS NULL AS crash_log
FROM sections s JOIN gc.server_log_sets l USING(server_id,log_id);

DO $$
BEGIN
    IF EXISTS(SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT ON gc.mission_log_links,gc.server_log_sets,gc.server_disconnects TO gc_web;
    END IF;
    IF EXISTS(SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT SELECT,INSERT ON gc.server_log_sets,gc.server_disconnects TO gc_worker;
        GRANT UPDATE(removed_at) ON gc.server_log_sets TO gc_worker;
    END IF;
END $$;
