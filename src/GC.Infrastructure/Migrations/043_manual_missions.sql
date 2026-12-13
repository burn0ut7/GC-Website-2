INSERT INTO gc.catalog_sources(repository,branch) VALUES('local/manual','manual') ON CONFLICT DO NOTHING;
