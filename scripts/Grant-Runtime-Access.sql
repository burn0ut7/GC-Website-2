-- Run after migrations as the database/schema owner in the GC database.
-- Create gc_web and gc_worker LOGIN roles with independently managed passwords first.
-- Neither runtime account owns tables or gets permission to run migrations.
GRANT USAGE ON SCHEMA gc TO gc_web, gc_worker;
GRANT SELECT ON gc.schema_migrations TO gc_web, gc_worker;
GRANT SELECT, INSERT, UPDATE ON gc.users, gc.external_identities TO gc_web;
GRANT SELECT, INSERT, UPDATE ON gc.account_preferences TO gc_web;
GRANT SELECT,INSERT ON gc.account_moderation_log TO gc_web;
GRANT SELECT,INSERT,UPDATE(positive,anonymous,revision,source,created_at) ON gc.mission_reviews TO gc_web;
GRANT SELECT,INSERT,UPDATE(body,removed_at,removed_by,id,anonymous_id,source,created_at) ON gc.mission_review_comments TO gc_web;
GRANT SELECT,INSERT,UPDATE ON gc.discord_role_display TO gc_web;
GRANT SELECT, INSERT ON gc.ingest_receipts TO gc_web;
GRANT SELECT ON gc.telemetry_batches TO gc_web;
GRANT SELECT ON gc.mission_batches,gc.mission_players,gc.session_events,gc.delivery_failures TO gc_web;
GRANT SELECT, INSERT, UPDATE ON gc.ingest_receipts TO gc_worker;
GRANT SELECT, INSERT ON gc.mission_batches,gc.session_events TO gc_worker;
GRANT UPDATE(hit_locations) ON gc.mission_batches TO gc_worker;
GRANT SELECT, INSERT, DELETE ON gc.mission_players,gc.combat_backfill TO gc_worker;
GRANT SELECT ON gc.closed_combat_sources TO gc_worker;
GRANT SELECT(started_at) ON gc.combat_backfill TO gc_web;
GRANT SELECT, INSERT, UPDATE, DELETE ON gc.delivery_failures TO gc_worker;
GRANT SELECT, INSERT ON gc.telemetry_batches TO gc_worker;
GRANT SELECT, INSERT, UPDATE ON gc.worker_heartbeat TO gc_worker;
GRANT USAGE ON SCHEMA gc_jobs TO gc_worker;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA gc_jobs TO gc_worker;
GRANT SELECT ON gc.worker_heartbeat TO gc_web;

-- Developer-only data explorer removal; all predicates and confirmation are enforced by the web routes.
GRANT DELETE ON gc.ingest_receipts,gc.telemetry_batches,gc.mission_batches,gc.mission_players,gc.session_events TO gc_web;
GRANT SELECT ON gc.catalog_sources,gc.catalog_missions,gc.catalog_sessions TO gc_web,gc_worker;
GRANT SELECT ON gc.legacy_missions,gc.legacy_mission_plays,gc.legacy_chart_activity,gc.legacy_totals,gc.catalog_legacy TO gc_web;
GRANT SELECT,INSERT,UPDATE(scenario_path,returned_at,present) ON gc.server_mission_inventory TO gc_web;
GRANT SELECT,INSERT ON gc.server_mod_first_seen TO gc_web;
GRANT SELECT,INSERT,UPDATE,DELETE ON gc.workshop_addon_cache TO gc_web;
GRANT SELECT,INSERT,UPDATE ON gc.catalog_browse_cache TO gc_web;
-- FOR SHARE validates an available mission while its launch manifest is snapshotted.
GRANT INSERT ON gc.catalog_missions TO gc_web;
GRANT UPDATE(available) ON gc.catalog_missions TO gc_web;
GRANT SELECT,UPDATE(name,description,tags,max_players,metadata,source_hash,updated_at) ON gc.editable_game_modes TO gc_web;
GRANT SELECT,INSERT ON gc.launch_packs TO gc_web;
GRANT SELECT,INSERT,UPDATE ON gc.mission_launch_requests TO gc_web;
GRANT SELECT, UPDATE(status,claim_id,claimed_at,outcome,finished_at) ON gc.mission_launch_requests TO gc_worker;
GRANT INSERT,UPDATE ON gc.catalog_sources,gc.catalog_missions TO gc_worker;
GRANT UPDATE ON gc.mission_players TO gc_worker;

GRANT SELECT,INSERT,DELETE ON gc.steam_link_challenges TO gc_web;
GRANT DELETE ON gc.external_identities TO gc_web;
GRANT SELECT ON gc.game_identity_observations,gc.verified_game_identities TO gc_web;
GRANT SELECT,INSERT,UPDATE ON gc.game_identity_observations TO gc_worker;

GRANT SELECT,INSERT,UPDATE,DELETE ON gc.patreon_connections,gc.patreon_link_challenges TO gc_web;

GRANT SELECT,INSERT,UPDATE ON gc.donation_preferences,gc.patreon_campaign_sync TO gc_web;
GRANT SELECT,INSERT,UPDATE,DELETE ON gc.patreon_campaign_members TO gc_web;
GRANT SELECT, INSERT ON gc.player_records TO gc_web;
GRANT SELECT, INSERT, UPDATE ON gc.discord_member_roles TO gc_web;
GRANT SELECT, INSERT ON gc.deleted_sessions TO gc_web;
GRANT SELECT ON gc.deleted_sessions TO gc_worker;
GRANT SELECT,INSERT,UPDATE ON gc.admin_action_posts,gc.admin_action_channel TO gc_web;
GRANT INSERT ON gc.admin_action_posts TO gc_worker;
GRANT SELECT,INSERT,UPDATE ON gc.aar_replay_posts TO gc_web;
GRANT UPDATE(aar_capture_server) ON gc.mission_launch_requests TO gc_worker;
GRANT SELECT, INSERT, UPDATE, DELETE ON gc.session_edits TO gc_web;
GRANT SELECT ON gc.session_edits TO gc_worker;
GRANT SELECT, INSERT, UPDATE, DELETE ON gc.community_events,gc.event_photos TO gc_web;
GRANT SELECT, INSERT, DELETE ON gc.event_reservations TO gc_web;
GRANT SELECT,INSERT,UPDATE ON gc.playtime_roles,gc.playtime_awards TO gc_web;
GRANT SELECT ON gc.eligible_play TO gc_web;
GRANT SELECT ON gc.mission_reporting,gc.reported_missions TO gc_web;
GRANT SELECT ON gc.mission_log_links,gc.server_log_sets,gc.server_disconnects TO gc_web;
GRANT SELECT,INSERT ON gc.server_log_sets,gc.server_disconnects TO gc_worker;
GRANT UPDATE(removed_at,reasons_indexed) ON gc.server_log_sets TO gc_worker;
GRANT UPDATE(reason_group,reason_code) ON gc.server_disconnects TO gc_worker;

GRANT SELECT, INSERT, UPDATE ON gc.game_host_status TO gc_worker;
GRANT SELECT ON gc.game_host_status TO gc_web;
GRANT SELECT ON gc.server_performance,gc.server_resource_samples TO gc_web;
GRANT SELECT,INSERT,DELETE ON gc.server_performance,gc.server_resource_samples TO gc_worker;
GRANT SELECT, INSERT, UPDATE ON gc.server_viewer TO gc_web;
GRANT EXECUTE ON FUNCTION gc.expire_replays() TO gc_worker;
GRANT SELECT, DELETE, UPDATE(remove_after) ON gc.expired_replay_files TO gc_worker;
GRANT SELECT,INSERT,UPDATE ON gc.media_spaces,gc.media_creators,gc.media_channels,gc.media_posts TO gc_web;
GRANT SELECT,INSERT ON gc.media_actions TO gc_web;
GRANT SELECT ON gc.media_gallery TO gc_web;
GRANT SELECT,INSERT,UPDATE,DELETE ON gc.media_deletions TO gc_web;
GRANT SELECT ON gc.visible_legacy TO gc_web;
GRANT UPDATE(staff_patch,hidden_plays,edited_by,updated_at) ON gc.catalog_missions TO gc_web;
GRANT SELECT,INSERT,UPDATE ON gc.workshop_releases TO gc_web;
GRANT SELECT ON gc.workshop_publisher TO gc_web;
GRANT SELECT,UPDATE ON gc.workshop_releases TO gc_worker;
GRANT SELECT,INSERT,UPDATE ON gc.workshop_publisher TO gc_worker;
GRANT SELECT,INSERT ON gc.workshop_runs TO gc_web;
GRANT SELECT,UPDATE ON gc.workshop_runs TO gc_worker;
GRANT INSERT ON gc.workshop_dispatch TO gc_web;
GRANT SELECT(singleton,session_id) ON gc.workshop_dispatch TO gc_web;
GRANT SELECT,UPDATE,DELETE ON gc.workshop_dispatch TO gc_worker;
GRANT SELECT ON gc.manual_packages,gc.manual_chunks,gc.manual_channel TO gc_web;
GRANT UPDATE ON gc.manual_channel TO gc_web;
GRANT SELECT,INSERT,DELETE ON gc.manual_packages,gc.manual_chunks TO gc_worker;
GRANT SELECT ON gc.manual_channel TO gc_worker;
GRANT SELECT,UPDATE ON gc.server_addon_state TO gc_web,gc_worker;
GRANT USAGE ON SEQUENCE gc.manual_packages_build_number_seq TO gc_worker;
