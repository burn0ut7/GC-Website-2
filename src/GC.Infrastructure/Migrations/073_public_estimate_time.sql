-- The public estimate and the paid member count can have different source times.
-- Existing rows have no verified estimate time, so wait for the next refresh.
ALTER TABLE gc.patreon_campaign_sync ADD COLUMN public_estimate_at timestamptz;
