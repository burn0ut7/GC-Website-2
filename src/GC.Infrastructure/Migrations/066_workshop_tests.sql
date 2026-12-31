ALTER TABLE gc.workshop_runs ADD COLUMN test_packages boolean NOT NULL DEFAULT false,
    ADD CONSTRAINT workshop_run_mode CHECK (NOT (test_packages AND publish));
ALTER TABLE gc.workshop_publisher ADD COLUMN full_test boolean NOT NULL DEFAULT false;
