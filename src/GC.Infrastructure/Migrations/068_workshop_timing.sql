ALTER TABLE gc.workshop_releases
    ADD COLUMN build_started_at timestamptz,
    ADD COLUMN workshop_at timestamptz,
    ADD COLUMN publish_seconds double precision,
    ADD COLUMN test_seconds double precision,
    ADD COLUMN activity jsonb NOT NULL DEFAULT '[]';
ALTER TABLE gc.workshop_runs ADD COLUMN activity jsonb NOT NULL DEFAULT '[]';

-- Keep the short steps that may otherwise occur between browser polls.
CREATE FUNCTION gc.workshop_activity() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.detail <> OLD.detail OR NEW.state <> OLD.state THEN
        NEW.activity := (CASE WHEN jsonb_array_length(OLD.activity)>=40 THEN OLD.activity - 0 ELSE OLD.activity END)
            || jsonb_build_object('at',now(),'message',NEW.detail);
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER workshop_release_activity BEFORE UPDATE OF state,detail ON gc.workshop_releases
    FOR EACH ROW EXECUTE FUNCTION gc.workshop_activity();
CREATE TRIGGER workshop_run_activity BEFORE UPDATE OF state,detail ON gc.workshop_runs
    FOR EACH ROW EXECUTE FUNCTION gc.workshop_activity();
