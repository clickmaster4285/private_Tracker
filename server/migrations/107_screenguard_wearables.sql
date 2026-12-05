-- 107_screenguard_wearables.sql
-- ScreenGuard v3.1: the PC's 4-class detector also sees wristwatches / smartwatches and
-- earbuds / handsfree, which office policy does not allow at the PC.
--   * The PC uploads WRISTWATCH_ALERT / EARBUDS_ALERT events (alert only — no lock row). The
--     API copies each into dlp_alerts with the same id (types "wristwatch" / "earbuds").
--   * Two Runtime Policies switches (default ON, need the ScreenGuard switch) decide whether the
--     PCs raise these alerts.
ALTER TABLE screen_guard_events DROP CONSTRAINT IF EXISTS screen_guard_events_type_chk;
ALTER TABLE screen_guard_events ADD CONSTRAINT screen_guard_events_type_chk CHECK (event_type IN (
    'SESSION_START', 'PERSON_ENTER', 'PERSON_ABSENT', 'PERSON_RETURN', 'CAPTURE_ALERT', 'PERSON_ALERT',
    'WRISTWATCH_ALERT', 'EARBUDS_ALERT', 'SESSION_END'));

ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS screenguard_watch BOOLEAN NOT NULL DEFAULT TRUE;
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS screenguard_earbuds BOOLEAN NOT NULL DEFAULT TRUE;

-- Snapshot per published version. NULL = published before this column existed: the bundle
-- omits screenguardWatch / screenguardEarbuds and the PC uses its default (on).
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS screenguard_watch BOOLEAN NULL;
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS screenguard_earbuds BOOLEAN NULL;
