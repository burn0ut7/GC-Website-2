-- Native RPL codes are one-based. Keep the raw codes, recompute only the
-- derived flag, and queue existing archives for a bounded, additive re-read.
ALTER TABLE gc.server_disconnects ALTER COLUMN flagged SET EXPRESSION AS
    (NOT coalesce(reason_group=1 AND reason_code IN (2,9),false));
ALTER TABLE gc.server_log_sets ADD COLUMN reasons_indexed boolean NOT NULL DEFAULT false;
DO $$
BEGIN
    IF EXISTS(SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT UPDATE(reasons_indexed) ON gc.server_log_sets TO gc_worker;
        GRANT UPDATE(reason_group,reason_code) ON gc.server_disconnects TO gc_worker;
    END IF;
END $$;
