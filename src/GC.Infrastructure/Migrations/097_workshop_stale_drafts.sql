-- The older publisher failed these comparisons before attempting any upload.
-- Keep the failed records and approvals intact. Ask the ordinary comparison
-- worker for new drafts only. No desktop session, approval or upload is created.
WITH latest AS (
    SELECT DISTINCT ON (mod) * FROM gc.workshop_releases ORDER BY mod,created_at DESC
)
INSERT INTO gc.workshop_releases(id,mod,requested_by,state,detail,dry_run)
SELECT gen_random_uuid(),r.mod,r.requested_by,'requested',
       'GitHub changed before upload. Preparing a new draft for review.',true
FROM latest r JOIN gc.workshop_runs b ON b.id=r.run_id
WHERE b.publish AND b.state='failed' AND r.state='failed'
    AND r.detail='GitHub changed. Prepare again.' AND r.upload_attempt=0
    AND r.updated_at>now()-interval '24 hours' AND NOT r.stop_requested
    AND r.approved_by=b.requested_by AND NOT r.dry_run
ON CONFLICT DO NOTHING;
