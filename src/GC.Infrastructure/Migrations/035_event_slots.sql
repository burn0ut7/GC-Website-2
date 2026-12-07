ALTER TABLE gc.community_events ADD COLUMN reserved_slots text[] NOT NULL DEFAULT '{}';
UPDATE gc.community_events SET description = 'A sample training event for the community event calendar.', revision = revision + 1
WHERE id = '47749c94-ab39-4bee-bad4-f06f1eb55d01' AND revision = 1 AND description = '';
