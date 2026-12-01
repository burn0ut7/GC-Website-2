-- Public campaign earnings are a separate Patreon estimate from member-level gross pledges.
ALTER TABLE gc.patreon_campaign_sync
    ADD COLUMN public_earnings_cents bigint CHECK (public_earnings_cents >= 0);
