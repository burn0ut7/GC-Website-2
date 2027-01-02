-- Identify the generated Workbench project without retaining a user profile path.
ALTER TABLE gc.workshop_releases ADD COLUMN build_directory uuid;
