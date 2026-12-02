-- 095_machine_pc_settings.sql
-- Per-PC settings set from the PC detail page, sent to the PC with /machines/self/sync:
--   away_lock_sec    : no face at the camera for this many seconds → face lock screen
--                      (unlocks by face). 0 = off. Face Gate PCs start at 60.
--   webcam_always_on : webcam runs whenever an employee is signed in (24/7), not only in
--                      their shift.
ALTER TABLE machines ADD COLUMN IF NOT EXISTS away_lock_sec INT NOT NULL DEFAULT 0;
ALTER TABLE machines ADD COLUMN IF NOT EXISTS webcam_always_on BOOLEAN NOT NULL DEFAULT TRUE;
UPDATE machines SET away_lock_sec = 60 WHERE face_gate AND away_lock_sec = 0;
