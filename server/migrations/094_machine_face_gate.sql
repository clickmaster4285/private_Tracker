-- 094_machine_face_gate.sql
-- Face Gate per PC: the PC signs into a locked-down "AlphaGate" account that only shows a
-- camera; the face of an employee assigned to this PC opens THAT employee's Windows profile.
-- Off by default. The DlpService reads it from /machines/self/sync.
ALTER TABLE machines ADD COLUMN IF NOT EXISTS face_gate BOOLEAN NOT NULL DEFAULT FALSE;
