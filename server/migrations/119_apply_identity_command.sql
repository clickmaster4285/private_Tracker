-- 119: Post-install OS Deploy name/IP push. Web PATCH on an installed PC queues
-- machine_commands.kind = 'apply_identity'; the DLP service applies hostname + static IP.
ALTER TABLE machine_commands DROP CONSTRAINT IF EXISTS machine_commands_kind_check;
ALTER TABLE machine_commands
    ADD CONSTRAINT machine_commands_kind_check
    CHECK (kind IN ('set_password', 'uninstall', 'backup_now', 'backup_restore', 'apply_identity'));
