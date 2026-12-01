-- 092_machine_admin_hardware.sql
-- PCs page: hardware details, the PC's local Windows accounts, and a managed Administrator.
--
-- hardware        JSON {manufacturer, model, serial, cpu, ramMb, diskGb, os} reported by the
--                 DlpService (WMI) — available right after install, before any login.
-- local_accounts  JSON array of the PC's local accounts {name, sid, enabled, isAdmin,
--                 isBuiltinAdmin, alphaManaged, profilePath, lastUse}.
-- admin_account   local account the web manages (kept enabled, profile delete-protected).
-- machine_commands one-shot commands for a PC (set_password). The password is wiped from
--                 the row the moment it is handed to the PC (status sent); the PC then
--                 reports applied / failed.

ALTER TABLE machines ADD COLUMN IF NOT EXISTS hardware       JSONB NOT NULL DEFAULT '{}'::jsonb;
ALTER TABLE machines ADD COLUMN IF NOT EXISTS local_accounts JSONB NOT NULL DEFAULT '[]'::jsonb;
ALTER TABLE machines ADD COLUMN IF NOT EXISTS admin_account  TEXT  NOT NULL DEFAULT '';
ALTER TABLE machines ADD COLUMN IF NOT EXISTS admin_protect  BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE machines ADD COLUMN IF NOT EXISTS admin_status   TEXT  NOT NULL DEFAULT '';

CREATE TABLE IF NOT EXISTS machine_commands (
    id           UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    machine_uuid UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    kind         TEXT NOT NULL CHECK (kind IN ('set_password')),
    target_user  TEXT NOT NULL,
    secret       TEXT NOT NULL DEFAULT '',
    status       TEXT NOT NULL DEFAULT 'pending'
                   CHECK (status IN ('pending', 'sent', 'applied', 'failed')),
    error        TEXT NOT NULL DEFAULT '',
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at   TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_machine_commands_pending
    ON machine_commands (machine_uuid, created_at) WHERE status = 'pending';
