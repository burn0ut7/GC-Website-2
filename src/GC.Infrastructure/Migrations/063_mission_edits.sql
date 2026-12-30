ALTER TABLE gc.catalog_missions
    ADD COLUMN staff_patch jsonb NOT NULL DEFAULT '{}',
    ADD COLUMN staff_source jsonb,
    ADD COLUMN hidden_plays text[] NOT NULL DEFAULT '{}',
    ADD COLUMN edited_by uuid;

-- Importers write source_hash even when reimporting the same commit. Capture
-- their latest values before applying only the fields staff have changed.
CREATE FUNCTION gc.apply_mission_edits() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    base jsonb;
    data jsonb;
    patch jsonb := NEW.staff_patch;
    fields text[] := ARRAY['missionType','tags','objectives','assetTypes','era','startTime','map','minPlayers'];
    keys text[];
BEGIN
    IF patch='{}' AND OLD.staff_source IS NULL THEN RETURN NEW; END IF;
    IF TG_ARGV[0]='import' OR OLD.staff_source IS NULL THEN
        base := jsonb_build_object('name',NEW.name,'author',NEW.author,'description',NEW.description,
            'maxPlayers',NEW.max_players,'labels',NEW.tags,'data',
            (SELECT coalesce(jsonb_object_agg(key,value),'{}') FROM jsonb_each(NEW.metadata->'data') WHERE key=ANY(fields)));
    ELSE
        base := OLD.staff_source;
    END IF;
    NEW.staff_source := CASE WHEN patch<>'{}' THEN base END;
    NEW.name := coalesce(patch->>'name',base->>'name');
    NEW.author := coalesce(patch->>'author',base->>'author');
    NEW.description := coalesce(patch->>'description',base->>'description');
    NEW.max_players := ((base || patch)->>'maxPlayers')::integer;
    data := (base->'data') || (patch - ARRAY['name','author','description','maxPlayers']);
    NEW.metadata := jsonb_set(NEW.metadata,'{data}',((NEW.metadata->'data') - fields) || data);
    -- Remove superseded labels while retaining importer-only dependency and faction tags.
    keys := ARRAY['missionType','tags','objectives','assetTypes','era','startTime'];
    NEW.tags := ARRAY(
        WITH previous AS (
            SELECT jsonb_array_elements_text(jsonb_build_array(base->'data'->k)) AS label
            FROM unnest(keys) k WHERE jsonb_typeof(base->'data'->k)='string'
            UNION ALL
            SELECT jsonb_array_elements_text(base->'data'->k) FROM unnest(keys) k WHERE jsonb_typeof(base->'data'->k)='array'
        )
        SELECT label FROM jsonb_array_elements_text(base->'labels') label
        WHERE NOT EXISTS (SELECT FROM previous p WHERE lower(p.label)=lower(label.value))
        UNION SELECT data->>k FROM unnest(keys) k WHERE jsonb_typeof(data->k)='string'
        UNION SELECT jsonb_array_elements_text(data->k) FROM unnest(keys) k WHERE jsonb_typeof(data->k)='array'
    );
    IF NOT patch ?| keys THEN NEW.tags := ARRAY(SELECT jsonb_array_elements_text(base->'labels')); END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER catalog_import BEFORE UPDATE OF source_hash ON gc.catalog_missions
    FOR EACH ROW EXECUTE FUNCTION gc.apply_mission_edits('import');
CREATE TRIGGER catalog_edit BEFORE UPDATE OF staff_patch ON gc.catalog_missions
    FOR EACH ROW EXECUTE FUNCTION gc.apply_mission_edits('edit');

-- Keep the original archive intact. Recalculate the linked catalog history only.
CREATE VIEW gc.visible_legacy AS
SELECT l.catalog_id,l.game,l.source_id,l.metadata,l.chart_samples,
    a.prior_plays,a.prior_last_day,p.events+a.prior_plays AS plays,
    greatest(p.latest,a.prior_last_day::timestamp AT TIME ZONE 'UTC') AS last_played,
    CASE WHEN p.latest IS NULL OR (p.latest AT TIME ZONE 'UTC')::date<a.prior_last_day
        THEN a.prior_last_day END AS last_day_only,m.hidden_plays
FROM gc.catalog_legacy l JOIN gc.catalog_missions m ON m.id=l.catalog_id
CROSS JOIN LATERAL (
    SELECT count(*) events,max(played_at) latest FROM gc.legacy_mission_plays e
    WHERE e.game=l.game AND e.source_id=l.source_id AND ('legacy/'||e.source_id||'/'||e.event_id)<>ALL(m.hidden_plays)
) p
CROSS JOIN LATERAL (
    SELECT CASE WHEN ('prior/'||l.source_id)=ANY(m.hidden_plays) THEN 0 ELSE l.prior_plays END prior_plays,
           CASE WHEN ('prior/'||l.source_id)<>ALL(m.hidden_plays) THEN l.prior_last_day END prior_last_day
) a;

DO $$ BEGIN
    IF EXISTS (SELECT FROM pg_roles WHERE rolname='gc_web') THEN
        GRANT SELECT ON gc.visible_legacy TO gc_web;
        GRANT UPDATE(staff_patch,hidden_plays,edited_by,updated_at) ON gc.catalog_missions TO gc_web;
    END IF;
END $$;
