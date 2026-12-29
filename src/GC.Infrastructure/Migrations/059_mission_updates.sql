-- Source changes and Workshop installations are independent of plays and of
-- the parser version included in the catalog cache hash.
ALTER TABLE gc.catalog_missions ADD COLUMN mission_changed_at timestamptz;

-- First-parent edits on gc-reforger-missions/dev through 59d4da7bf096c92d025469252a09fb9957f734c9.
-- Include layer changes, exclude additions, removals and pre-merge edits.
UPDATE gc.catalog_missions m SET mission_changed_at=v.changed::timestamptz
FROM (VALUES
    ('Missions/Wade/HouseCall.conf','2026-12-29T01:05:29-07:00'),
    ('Missions/Wade/ChalkLine.conf','2026-12-29T01:04:52-07:00'),
    ('Missions/Burn0ut7/WookieeSchool.conf','2026-12-27T23:23:56-05:00'),
    ('Missions/Wade/TheLocalFiles.conf','2026-12-27T23:23:56-05:00'),
    ('Missions/Wade/RangerRaid.conf','2026-12-27T23:23:56-05:00'),
    ('Missions/Fruz/Operation_Tampa.conf','2026-12-26T09:55:03-05:00'),
    ('Missions/Fruz/Korengal Vacation.conf','2026-12-26T09:54:59-05:00'),
    ('Missions/Wade/NightSeizure.conf','2026-12-23T04:12:58-05:00')
) v(path,changed)
WHERE lower(m.repository)='global-conflicts-arma/gc-reforger-missions' AND m.scenario_path=v.path;

CREATE TABLE gc.server_mod_first_seen (
    server_id uuid NOT NULL,
    addon_id text NOT NULL,
    added_at timestamptz,
    PRIMARY KEY(server_id,addon_id)
);
DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT,INSERT ON gc.server_mod_first_seen TO gc_web;
    END IF;
END $$;
