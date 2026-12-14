-- 122_machine_gate_otp.sql
-- One-time password sign-in at the Face Gate screen (no working camera / face not enrolled).
-- An administrator creates a password on the web for ONE employee on ONE PC; the employee types
-- their user name + that password on the gate screen (F2) and their own Windows profile opens.
--   code_hash        SHA-256 hex of "<machine uuid>|<password>" — the password itself is never stored
--   expires_at       5..60 minutes after it was created (default 10)
--   used_at          set the moment it opens a profile (works once)
--   failed_attempts  wrong passwords typed for this employee on this PC while the row was active;
--                    at 5 the row is expired and a new password is needed
--   created_by       web user id (users.id as text — like machine_assignments.tracking_stopped_by)
CREATE TABLE IF NOT EXISTS machine_gate_otps (
    id              UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    machine_uuid    UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    employee_id     VARCHAR(20) NOT NULL REFERENCES employees(employee_id) ON DELETE CASCADE,
    code_hash       TEXT NOT NULL,
    created_by      TEXT NOT NULL DEFAULT '',
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    expires_at      TIMESTAMPTZ NOT NULL,
    used_at         TIMESTAMPTZ,
    failed_attempts INTEGER NOT NULL DEFAULT 0
);

-- The verify call reads the newest unused row of one employee on one PC.
CREATE INDEX IF NOT EXISTS idx_machine_gate_otps_live
    ON machine_gate_otps (machine_uuid, employee_id, created_at DESC)
    WHERE used_at IS NULL;
