ALTER TABLE gc.workshop_releases
    ADD COLUMN upload_evidence text NOT NULL DEFAULT '',
    ADD COLUMN upload_phase text NOT NULL DEFAULT '' CHECK (upload_phase IN ('','queued','checking','sending','waiting'));
