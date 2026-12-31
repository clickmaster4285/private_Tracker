-- 134_lock_delivery_status.sql
-- "Did my unlock arrive?" The web shows, per lock, whether the PC has received the unlock.
--   last_poll_at  the PC last asked for this lock's state (it asks every 5 s while locked)
--   delivered_at  the server first answered "unlocked" to the PC
--   applied_at    the PC confirmed it removed the lock screen (client 0.0.98+)
ALTER TABLE screen_guard_locks ADD COLUMN IF NOT EXISTS last_poll_at TIMESTAMPTZ;
ALTER TABLE screen_guard_locks ADD COLUMN IF NOT EXISTS delivered_at TIMESTAMPTZ;
ALTER TABLE screen_guard_locks ADD COLUMN IF NOT EXISTS applied_at TIMESTAMPTZ;
-- Locks unlocked before this column existed are history: count them as delivered.
UPDATE screen_guard_locks SET delivered_at = unlocked_at WHERE unlocked_at IS NOT NULL AND delivered_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_screen_guard_locks_undelivered
    ON screen_guard_locks (unlocked_at) WHERE unlocked_at IS NOT NULL AND delivered_at IS NULL;
