-- 123_wifi_block_alerts.sql
-- Runtime Policies:
--   wifi_alerts — alert when a PC connects, or tries to connect, to a Wi-Fi network (default ON)
--   wifi_block  — switch the Wi-Fi adapters of the PCs off (default OFF: a PC whose only network
--                 is Wi-Fi is never switched off by the PC itself, see WifiGuardWorker)
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS wifi_alerts BOOLEAN NOT NULL DEFAULT TRUE;
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS wifi_block BOOLEAN NOT NULL DEFAULT FALSE;

-- Snapshot per published version. NULL = published before this column: PC uses code defaults
-- (alerts on, block off).
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS wifi_alerts BOOLEAN NULL;
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS wifi_block BOOLEAN NULL;
