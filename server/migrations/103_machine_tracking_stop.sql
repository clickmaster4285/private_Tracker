-- 103_machine_tracking_stop.sql
-- "Remove restrictions" for ONE employee on ONE PC (PC page → employee → Remove / Re-add restrictions).
-- While the employee whose restrictions are removed is the one signed in at that PC, the DlpService
-- pauses every blocker (reason tracking_stopped — the same path as a Windows administrator at the
-- screen), restores Defender's baseline and lifts that Windows account's sign-in hours; the tracker in
-- that account records nothing (apps, browser, screenshots, webcam / ScreenGuard, live view) and shows
-- no face lock / policy screen. Other employees on the same PC stay fully restricted.
-- The PC reads it from POST /machines/self/sync (accounts[].trackingStopped / trackingStoppedUntil).
--   tracking_stopped        the switch (FALSE = restricted + tracked, the default)
--   tracking_stopped_at     when the restrictions were removed (NULL while restricted)
--   tracking_stopped_by     web user id (users.id as text — like screen_guard_locks.unlocked_by);
--                           the name is resolved at read time
--   tracking_stopped_until  when the restrictions come back by themselves (NULL = until an admin
--                           re-adds them). The API resets expired rows every 60 s; the PC also
--                           expires the entry locally at that time (works offline).
-- In effect = tracking_stopped AND (tracking_stopped_until IS NULL OR tracking_stopped_until > NOW()).
ALTER TABLE machine_assignments ADD COLUMN IF NOT EXISTS tracking_stopped       BOOLEAN     NOT NULL DEFAULT FALSE;
ALTER TABLE machine_assignments ADD COLUMN IF NOT EXISTS tracking_stopped_at    TIMESTAMPTZ;
ALTER TABLE machine_assignments ADD COLUMN IF NOT EXISTS tracking_stopped_by    TEXT        NOT NULL DEFAULT '';
ALTER TABLE machine_assignments ADD COLUMN IF NOT EXISTS tracking_stopped_until TIMESTAMPTZ;

-- The 60 s expiry sweep reads only rows with an end time (normally none, or a handful).
CREATE INDEX IF NOT EXISTS idx_machine_assignments_tracking_until
    ON machine_assignments (tracking_stopped_until)
    WHERE tracking_stopped AND tracking_stopped_until IS NOT NULL;
