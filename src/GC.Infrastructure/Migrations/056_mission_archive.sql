-- The public mission archive has no players, launch requests or synthetic sessions.
-- Each old Reforger missionId is a world GUID. Only reviewed scenario mappings
-- can contribute history to a current mission. Arma 3 uses its own PBO slug.
CREATE TABLE gc.legacy_missions (
    game text NOT NULL CHECK (game IN ('reforger','arma3')),
    source_id text NOT NULL,
    name text NOT NULL,
    metadata jsonb NOT NULL CHECK (jsonb_typeof(metadata)='object'),
    state text NOT NULL CHECK (state IN ('linked','merged','disabled','removed','archive')),
    repository text,
    scenario_guid text,
    target_scenario text,
    prior_plays integer NOT NULL DEFAULT 0 CHECK (prior_plays>=0),
    prior_last_day date,
    PRIMARY KEY (game,source_id),
    CHECK ((prior_plays>0)=(prior_last_day IS NOT NULL)),
    CHECK ((game='arma3')=(state='archive')),
    CHECK (game='arma3' OR (source_id ~ '^[A-F0-9]{16}$' AND repository IS NOT NULL)),
    CHECK ((state='linked')=(target_scenario IS NOT NULL)),
    CHECK (target_scenario IS NULL OR target_scenario ~ '^[A-F0-9]{16}$'),
    CHECK (scenario_guid IS NULL OR scenario_guid ~ '^[A-F0-9]{16}$'),
    CHECK (state<>'linked' OR scenario_guid IS NULL OR scenario_guid=target_scenario),
    UNIQUE (repository,target_scenario)
);

CREATE TABLE gc.legacy_mission_plays (
    game text NOT NULL,
    source_id text NOT NULL,
    event_id text NOT NULL,
    played_at timestamptz NOT NULL,
    session_start timestamptz,
    session_end timestamptz,
    outcome text,
    timing_review boolean NOT NULL DEFAULT false,
    PRIMARY KEY (game,source_id,event_id),
    FOREIGN KEY (game,source_id) REFERENCES gc.legacy_missions(game,source_id)
);
CREATE UNIQUE INDEX legacy_reforger_event ON gc.legacy_mission_plays(event_id) WHERE game='reforger';
CREATE INDEX legacy_play_date ON gc.legacy_mission_plays(game,source_id,played_at DESC);

-- Adjacent samples on the old chart share only a title. They are review
-- evidence for catalog zeroes and never increase a play count.
CREATE TABLE gc.legacy_chart_activity (
    source_id text NOT NULL,
    game text NOT NULL DEFAULT 'reforger' CHECK (game='reforger'),
    first_sample timestamptz NOT NULL,
    last_sample timestamptz NOT NULL,
    samples integer NOT NULL CHECK (samples>0),
    peak integer NOT NULL CHECK (peak>0),
    PRIMARY KEY (source_id,first_sample),
    CHECK (last_sample>=first_sample),
    FOREIGN KEY (game,source_id) REFERENCES gc.legacy_missions(game,source_id)
);

CREATE VIEW gc.legacy_totals AS
SELECT m.*, coalesce(p.events,0)+m.prior_plays AS plays,
    greatest(p.latest,m.prior_last_day::timestamp AT TIME ZONE 'UTC') AS last_played,
    CASE WHEN p.latest IS NULL OR (p.latest AT TIME ZONE 'UTC')::date<m.prior_last_day
         THEN m.prior_last_day END AS last_day_only,
    coalesce(c.samples,0) AS chart_samples
FROM gc.legacy_missions m
LEFT JOIN (
    SELECT game,source_id,count(*) AS events,max(played_at) AS latest
    FROM gc.legacy_mission_plays GROUP BY game,source_id
) p USING(game,source_id)
LEFT JOIN (
    SELECT game,source_id,sum(samples) AS samples FROM gc.legacy_chart_activity GROUP BY game,source_id
) c USING(game,source_id);

-- This join works before or after the first GitHub sync and survives a rename.
-- A changed world, reused path, title match or merged alias cannot claim the credit.
CREATE VIEW gc.catalog_legacy AS
SELECT m.id AS catalog_id,l.*
FROM gc.legacy_totals l JOIN gc.catalog_missions m
    ON m.repository=l.repository AND m.scenario_guid=l.target_scenario AND m.world_guid=l.source_id
WHERE l.game='reforger' AND l.state='linked';

DO $$
BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT ON gc.legacy_missions,gc.legacy_mission_plays,gc.legacy_chart_activity,
            gc.legacy_totals,gc.catalog_legacy TO gc_web;
    END IF;
END $$;
