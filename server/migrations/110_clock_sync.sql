-- 110_clock_sync.sql
-- Runtime Policies switch "Sync PC clock & time zone" (default ON). When on, every PC's
-- Windows service sets the clock (and the org time zone, DEFAULT_SHIFT_TIMEZONE) from the
-- API server at install / service start and every 15 minutes.
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS clock_sync BOOLEAN NOT NULL DEFAULT TRUE;

-- Snapshot per published version. NULL = published before this column existed: the bundle
-- omits clockSync and the PC uses its default (on).
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS clock_sync BOOLEAN NULL;
