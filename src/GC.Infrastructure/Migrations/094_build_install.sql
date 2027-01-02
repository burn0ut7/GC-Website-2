-- Only requests made with the explicit build-and-install action change the host.
ALTER TABLE gc.workshop_runs ADD COLUMN install_after_build boolean NOT NULL DEFAULT false,
    ADD CONSTRAINT install_only_server_builds CHECK (NOT install_after_build OR manual);
