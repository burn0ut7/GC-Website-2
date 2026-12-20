-- Publish only sanitized Workshop IDs and labels from the game host.
ALTER TABLE gc.game_host_status ADD COLUMN launch_mods jsonb;
