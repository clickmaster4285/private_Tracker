-- 121_disk_offline_tamper.sql
-- Runtime Policies:
--   disk_change_alerts   — alert when a fixed internal drive is added or removed (default ON)
--   offline_tamper_siren — while the PC cannot reach the server, play a speaker siren for
--                          unusual activity (disk change, USB plug, power/shutdown) (default ON)
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS disk_change_alerts BOOLEAN NOT NULL DEFAULT TRUE;
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS offline_tamper_siren BOOLEAN NOT NULL DEFAULT TRUE;

-- Snapshot per published version. NULL = published before this column: PC uses code defaults (on).
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS disk_change_alerts BOOLEAN NULL;
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS offline_tamper_siren BOOLEAN NULL;
