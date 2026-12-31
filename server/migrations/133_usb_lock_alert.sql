-- 133_usb_lock_alert.sql
-- A USB storage device plugged in while USB is blocked locks the PC (administrator unlock) and is
-- uploaded as USB_ALERT with the camera picture and the screenshot.
ALTER TABLE screen_guard_events DROP CONSTRAINT IF EXISTS screen_guard_events_type_chk;
ALTER TABLE screen_guard_events ADD CONSTRAINT screen_guard_events_type_chk CHECK (event_type IN (
    'SESSION_START', 'PERSON_ENTER', 'PERSON_ABSENT', 'PERSON_RETURN', 'CAPTURE_ALERT', 'PERSON_ALERT',
    'WRISTWATCH_ALERT', 'EARBUDS_ALERT', 'USB_ALERT', 'SESSION_END'));
