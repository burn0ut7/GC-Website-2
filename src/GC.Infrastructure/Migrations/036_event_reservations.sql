ALTER TABLE gc.community_events
    ADD COLUMN roster_mission uuid,
    ADD COLUMN roster_title text NOT NULL DEFAULT '',
    ADD COLUMN roster jsonb NOT NULL DEFAULT '[]',
    ADD COLUMN slot_gate text NOT NULL DEFAULT 'locked' CHECK (slot_gate IN ('locked','open','scheduled')),
    ADD COLUMN unlock_at timestamptz,
    ADD CHECK (slot_gate <> 'scheduled' OR unlock_at IS NOT NULL);
CREATE TABLE gc.event_reservations (
    event_id uuid NOT NULL REFERENCES gc.community_events(id) ON DELETE CASCADE,
    slot_no integer NOT NULL CHECK (slot_no >= 0),
    user_id uuid NOT NULL REFERENCES gc.users(id) ON DELETE CASCADE,
    PRIMARY KEY (event_id, slot_no),
    UNIQUE (event_id, user_id)
);

-- Give the original, untouched demonstration event a published roster to preview.
UPDATE gc.community_events e
SET roster_mission=m.id, roster_title=m.name, roster=m.metadata #> '{data,generated,playerSlots}', revision=e.revision+1
FROM gc.catalog_missions m
WHERE e.id='47749c94-ab39-4bee-bad4-f06f1eb55d01' AND e.revision=2
  AND e.description='A sample training event for the community event calendar.'
  AND e.title='Example field exercise' AND cardinality(e.reserved_slots)=0
  AND lower(m.repository)='global-conflicts-arma/gc-reforger-missions' AND m.scenario_guid='239EBC4BE53743C4'
  AND m.listed AND m.available AND jsonb_typeof(m.metadata #> '{data,generated,playerSlots}')='array'
  AND m.metadata #> '{data,generated,playerSlots}' <> '[]'::jsonb;
