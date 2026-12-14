ALTER TABLE gc.game_host_status ADD COLUMN max_players integer CHECK (max_players > 0);
