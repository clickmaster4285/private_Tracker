-- 131_stop_siren_command.sql
-- Admin "Stop siren" control: machine_commands.kind = 'stop_siren'.
ALTER TABLE machine_commands DROP CONSTRAINT IF EXISTS machine_commands_kind_check;
ALTER TABLE machine_commands
    ADD CONSTRAINT machine_commands_kind_check
    CHECK (kind IN ('set_password', 'uninstall', 'backup_now', 'backup_restore', 'apply_identity',
                    'collect_diagnostics', 'stop_siren'));
