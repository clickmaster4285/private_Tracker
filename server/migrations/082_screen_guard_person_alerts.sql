-- ScreenGuard person alerts: the PC also locks when 2+ faces are within the detection distance
-- (multiple_persons) or someone who is not the logged-in employee sits in front of it
-- (unknown_person). The PC uploads these as PERSON_ALERT events (payload.reason, payload.lock);
-- the lock row records why the PC was locked.
ALTER TABLE screen_guard_events DROP CONSTRAINT IF EXISTS screen_guard_events_type_chk;
ALTER TABLE screen_guard_events ADD CONSTRAINT screen_guard_events_type_chk CHECK (event_type IN (
    'SESSION_START', 'PERSON_ENTER', 'PERSON_ABSENT', 'PERSON_RETURN', 'CAPTURE_ALERT', 'PERSON_ALERT',
    'SESSION_END'));

ALTER TABLE screen_guard_locks ADD COLUMN IF NOT EXISTS reason TEXT NOT NULL DEFAULT 'capture';
