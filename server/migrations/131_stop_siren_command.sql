-- 131_stop_siren_command.sql
-- Admin "Stop siren" control: an admin queues machine_commands.kind = 'stop_siren' for one PC
-- (POST /machines/:id/stop-siren) or for every reachable PC (POST /machines/stop-siren-all).
-- The PC's DLP service stops the local tamper siren and snoozes it briefly so it cannot
-- immediately re-sound. Only reaches a PC that can still reach the server (a genuinely offline
-- PC stops its own siren the moment it reconnects).

ALTER TABLE machine_commands DROP CONSTRAINT IF EXISTS machine_commands_kind_check;
ALTER TABLE machine_commands
    ADD CONSTRAINT machine_commands_kind_check
    CHECK (kind IN ('set_password', 'uninstall', 'backup_now', 'backup_restore', 'apply_identity',
                    'collect_diagnostics', 'stop_siren'));
