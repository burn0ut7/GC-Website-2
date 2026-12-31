-- A replacement player never inherits a previous holder's briefing invitation.
ALTER TABLE gc.event_reservations ADD COLUMN claim_id uuid NOT NULL DEFAULT gen_random_uuid();
CREATE UNIQUE INDEX event_claim_identity ON gc.event_reservations(claim_id);

-- Keep existing invitations only for the actual reservations that held them.
UPDATE gc.community_events e
SET briefings=(
    SELECT jsonb_object_agg(b.key, (b.value - 'grants') || jsonb_build_object('grants','[]'::jsonb,'invitations',(
        SELECT coalesce(jsonb_agg(r.claim_id),'[]'::jsonb)
        FROM gc.event_reservations r
        WHERE r.event_id=e.id AND b.value->'grants' @> jsonb_build_array(r.slot_no)
            AND coalesce(nullif(e.roster->r.slot_no->>'faction',''),e.roster->r.slot_no->>'loadoutFaction')=b.key
    )))
    FROM jsonb_each(e.briefings) b
)
WHERE briefings<>'{}'::jsonb;

-- Bounded, independent media for an event. Replacing a photo gives it a new URL.
CREATE TABLE gc.event_photos (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    event_id uuid NOT NULL REFERENCES gc.community_events(id) ON DELETE CASCADE,
    position smallint NOT NULL CHECK (position BETWEEN 0 AND 3),
    alt text NOT NULL CHECK (length(alt)<=120),
    image bytea NOT NULL CHECK (octet_length(image) BETWEEN 1 AND 716800),
    preview bytea NOT NULL CHECK (octet_length(preview) BETWEEN 1 AND 102400),
    UNIQUE(event_id,position) DEFERRABLE INITIALLY DEFERRED
);
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT,INSERT,UPDATE,DELETE ON gc.event_photos TO gc_web;
    END IF;
END $$;
