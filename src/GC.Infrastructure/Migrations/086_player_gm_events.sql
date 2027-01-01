-- A profile can check for actions without scanning unrelated players or combat events.
-- The existing session_event_type index already covers per-mission lookups.
CREATE INDEX session_admin_by_actor ON gc.session_events(lower(actor))
    WHERE event_type='admin' AND actor<>'';
