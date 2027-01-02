CREATE TABLE gc.launch_versions (
    server_id uuid PRIMARY KEY,
    revision uuid NOT NULL,
    versions jsonb NOT NULL CHECK (jsonb_typeof(versions)='object')
);

-- Start from the last successful website selection, including an explicit return to latest.
INSERT INTO gc.launch_versions(server_id,revision,versions)
SELECT DISTINCT ON (server_id) server_id,request_id,manifest->'modSelection'->'versions'
FROM gc.mission_launch_requests
WHERE status='completed' AND requester_identity LIKE 'website:%'
  AND jsonb_typeof(manifest->'modSelection'->'versions')='object'
ORDER BY server_id,requested_at DESC,request_id DESC;
