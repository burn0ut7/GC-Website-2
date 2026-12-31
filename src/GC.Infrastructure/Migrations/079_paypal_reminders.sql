ALTER TABLE gc.donation_preferences
    ADD COLUMN paypal_days integer NOT NULL DEFAULT 30 CHECK (paypal_days IN (30,60,90)),
    ADD COLUMN paypal_next_at timestamptz,
    ADD COLUMN paypal_failures integer NOT NULL DEFAULT 0;
CREATE INDEX donation_reminder_due ON gc.donation_preferences(paypal_next_at)
    WHERE paypal_next_at IS NOT NULL;
