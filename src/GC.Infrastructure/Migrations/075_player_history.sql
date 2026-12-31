-- First appearance across all hosts, independent of the player name or connected accounts.
CREATE INDEX mission_player_history ON gc.mission_players(lower(identity),server_id,mission_id);

-- Older reports have no platform. A missing Steam identity proves nothing about console use.
ALTER TABLE gc.mission_players ADD COLUMN platform text CHECK (platform IN ('steam','xbox','psn'));
