-- A header can be listed by path before its author commits the native scenario identity.
ALTER TABLE gc.catalog_missions ALTER COLUMN scenario_guid DROP NOT NULL;
ALTER TABLE gc.catalog_missions ADD CHECK (scenario_guid IS NOT NULL OR NOT available);
CREATE UNIQUE INDEX catalog_pending_scenario_path ON gc.catalog_missions(repository, scenario_path)
WHERE scenario_guid IS NULL;
