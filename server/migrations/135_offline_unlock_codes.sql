-- 135_offline_unlock_codes.sql
-- Unlock a locked PC that has no network: the lock screen shows a request code, the employee reads it
-- to the administrator by phone, the web gives the answer code, the employee types it on the PC.
-- One row per answer code the web gave out (who, when, for which PC), and when the PC used it.
CREATE TABLE IF NOT EXISTS offline_unlock_codes (
    id             BIGSERIAL PRIMARY KEY,
    machine_uuid   UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    request_code   TEXT NOT NULL,                 -- the 8 digits shown on the PC
    issued_by      TEXT NOT NULL DEFAULT '',      -- users.id; '' = the PC reported a code this server never gave
    issued_by_name TEXT NOT NULL DEFAULT '',
    issued_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    lock_id        BIGINT,                        -- screen_guard_locks.id when the admin started from a listed lock
    event_id       UUID,                          -- the lock's alert id, reported by the PC when it used the code
    used_at        TIMESTAMPTZ
);
CREATE INDEX IF NOT EXISTS idx_offline_unlock_codes_machine ON offline_unlock_codes (machine_uuid, request_code);
CREATE INDEX IF NOT EXISTS idx_offline_unlock_codes_lock ON offline_unlock_codes (lock_id) WHERE lock_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_offline_unlock_codes_event ON offline_unlock_codes (event_id) WHERE event_id IS NOT NULL;
