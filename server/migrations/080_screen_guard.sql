-- ScreenGuard (phone-capture detection + P01 face session on the employee's shift webcam).
-- The employee PC runs the full flow locally and uploads every event; the id is minted on
-- the PC so a re-sent event is idempotent. CAPTURE_ALERT rows may carry an annotated JPEG
-- snapshot stored under SCREEN_GUARD_MEDIA_DIR (snapshot_rel_path).
CREATE TABLE IF NOT EXISTS screen_guard_events (
    id                UUID PRIMARY KEY,
    employee_id       VARCHAR(20)  NOT NULL REFERENCES employees(employee_id) ON DELETE CASCADE,
    machine_id        TEXT         NOT NULL DEFAULT '',
    session_id        UUID         NOT NULL,
    event_type        TEXT         NOT NULL,
    person_id         TEXT         NOT NULL DEFAULT '',
    occurred_at       TIMESTAMPTZ  NOT NULL,
    front_s           DOUBLE PRECISION,
    present_total_s   DOUBLE PRECISION NOT NULL DEFAULT 0,
    absent_total_s    DOUBLE PRECISION NOT NULL DEFAULT 0,
    capture_prob      DOUBLE PRECISION,
    payload           JSONB        NOT NULL DEFAULT '{}'::jsonb,
    snapshot_rel_path TEXT         NOT NULL DEFAULT '',
    snapshot_bytes    INT          NOT NULL DEFAULT 0,
    synced_at         TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    CONSTRAINT screen_guard_events_type_chk CHECK (event_type IN (
        'SESSION_START', 'PERSON_ENTER', 'PERSON_ABSENT', 'PERSON_RETURN', 'CAPTURE_ALERT', 'SESSION_END'))
);

CREATE INDEX IF NOT EXISTS idx_screen_guard_events_emp_time
    ON screen_guard_events (employee_id, occurred_at DESC);
CREATE INDEX IF NOT EXISTS idx_screen_guard_events_type_time
    ON screen_guard_events (event_type, occurred_at DESC);
CREATE INDEX IF NOT EXISTS idx_screen_guard_events_session
    ON screen_guard_events (session_id, occurred_at);
