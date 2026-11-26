-- ScreenGuard lock-on-capture: when the PC raises a capture alert it locks its screen at once
-- (offline-first) and marks that alert with payload.lock = true. The upload of that alert creates
-- one lock row here; only an admin can unlock it from the web. The PC polls the lock by the
-- alert's id and removes its lock screen when unlocked_at is set.
CREATE TABLE IF NOT EXISTS screen_guard_locks (
    id           BIGSERIAL PRIMARY KEY,
    event_id     UUID         NOT NULL UNIQUE,
    employee_id  VARCHAR(20)  NOT NULL REFERENCES employees(employee_id) ON DELETE CASCADE,
    machine_id   TEXT         NOT NULL DEFAULT '',
    locked_at    TIMESTAMPTZ  NOT NULL,
    capture_prob DOUBLE PRECISION,
    unlocked_at  TIMESTAMPTZ,
    unlocked_by  TEXT         NOT NULL DEFAULT '',
    unlock_note  TEXT         NOT NULL DEFAULT '',
    created_at   TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_screen_guard_locks_active
    ON screen_guard_locks (locked_at DESC) WHERE unlocked_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_screen_guard_locks_emp
    ON screen_guard_locks (employee_id, locked_at DESC);
