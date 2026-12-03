-- 098: "Remove tracker" from the web (PC detail page). New machine command kind 'uninstall':
-- the PC's LocalSystem service clears every policy and runs the uninstaller silently.
ALTER TABLE machine_commands DROP CONSTRAINT IF EXISTS machine_commands_kind_check;
ALTER TABLE machine_commands
    ADD CONSTRAINT machine_commands_kind_check CHECK (kind IN ('set_password', 'uninstall'));
