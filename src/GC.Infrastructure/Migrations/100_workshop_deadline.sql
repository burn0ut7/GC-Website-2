-- A single approved Lobby pass has a wall-clock deadline across all steps.
ALTER TABLE gc.workshop_releases ADD COLUMN attempt_deadline timestamptz;
