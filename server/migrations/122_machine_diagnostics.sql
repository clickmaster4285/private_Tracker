-- 122_machine_diagnostics.sql
-- Remote diagnostics: an admin queues machine_commands.kind = 'collect_diagnostics'; the PC's
-- tracker service runs read-only checks (camera devices + drivers, camera privacy, who uses the
-- webcam, signed-in users, tracker processes, recent errors) and uploads the text report
-- (POST /api/v1/machines/self/diagnostics). No port is opened on the PC: it rides the tracker's
-- own outbound connection, so the network lockdown stays intact.

ALTER TABLE machine_commands DROP CONSTRAINT IF EXISTS machine_commands_kind_check;
ALTER TABLE machine_commands
    ADD CONSTRAINT machine_commands_kind_check
    CHECK (kind IN ('set_password', 'uninstall', 'backup_now', 'backup_restore', 'apply_identity',
                    'collect_diagnostics'));

CREATE TABLE IF NOT EXISTS machine_diagnostics (
    id           BIGSERIAL PRIMARY KEY,
    machine_uuid UUID NOT NULL,
    command_id   UUID NULL,
    report       TEXT NOT NULL,
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_machine_diagnostics_machine ON machine_diagnostics (machine_uuid, created_at DESC);
