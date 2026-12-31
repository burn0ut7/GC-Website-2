ALTER TABLE gc.workshop_runs ADD COLUMN manual boolean NOT NULL DEFAULT false,
    ADD COLUMN manual_mods text[] NOT NULL DEFAULT '{}',
    ADD CONSTRAINT manual_never_publishes CHECK (NOT manual OR (NOT publish AND NOT test_packages));
CREATE TABLE gc.manual_packages (
    id uuid PRIMARY KEY REFERENCES gc.workshop_runs(id),
    built_at timestamptz NOT NULL DEFAULT now(),
    revisions jsonb NOT NULL,
    bytes bigint NOT NULL CHECK(bytes>0),
    sha256 text NOT NULL CHECK(sha256 ~ '^[a-f0-9]{64}$')
);
CREATE TABLE gc.manual_chunks (
    package uuid REFERENCES gc.manual_packages(id) ON DELETE CASCADE,
    part integer NOT NULL,
    payload bytea NOT NULL,
    PRIMARY KEY(package,part)
);
CREATE TABLE gc.manual_channel (
    singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
    active uuid REFERENCES gc.manual_packages(id),
    changed_by uuid,
    changed_at timestamptz
);
INSERT INTO gc.manual_channel DEFAULT VALUES;
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT ON gc.manual_packages,gc.manual_chunks,gc.manual_channel TO gc_web;
        GRANT UPDATE ON gc.manual_channel TO gc_web;
    END IF;
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_worker') THEN
        GRANT SELECT,INSERT,DELETE ON gc.manual_packages,gc.manual_chunks TO gc_worker;
        GRANT SELECT ON gc.manual_channel TO gc_worker;
    END IF;
END $$;
