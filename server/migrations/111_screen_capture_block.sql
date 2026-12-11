-- 111_screen_capture_block.sql
-- Runtime Policies switch "Block screenshots & screen recording" (default ON). When on, every PC:
--   * removes the Snipping Tool, Xbox Game Bar and Clipchamp apps (and stops their re-install),
--   * turns off Windows Game DVR recording (policy AllowGameDVR = 0),
--   * turns off Edge / Chrome screen capture (ScreenCaptureAllowed = 0) and Edge's screenshot tool,
--   * swallows Print Screen, Win+Shift+S, Win+PrtScn, Win+Alt+R and Win+G in the employee session,
--   * stops any screen-capture program the moment it starts.
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS screen_capture_block BOOLEAN NOT NULL DEFAULT TRUE;

-- Snapshot per published version. NULL = published before this column existed: the bundle
-- omits screenCaptureBlock and the PC leaves screen capture alone.
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS screen_capture_block BOOLEAN NULL;
