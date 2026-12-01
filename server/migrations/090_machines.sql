-- 090_machines.sql
-- PC-first registration + Windows account provisioning.
--
-- machines             One row per physical PC. The DlpService registers the PC at install
--                      (shared install key) and gets its OWN token, so the PC is known before
--                      any employee logs in. Hostname, IP addresses, MAC and OS are refreshed on
--                      every sync.
-- machine_assignments  Which employees use which PC. For each one the DlpService creates a
--                      local, passwordless Windows account named after the employee, reports
--                      its SID back, and the tracker in that account signs in automatically.
--
-- Assignment status:   pending  → admin assigned, PC has not created the account yet
--                      created  → Windows account exists (windows_sid filled)
--                      failed   → PC could not create it (last_error says why)
--                      removing → admin removed it / employee deleted; PC must disable it
--                      removed  → PC disabled the account (row kept for history)

CREATE TABLE IF NOT EXISTS machines (
    id             UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    machine_id     TEXT NOT NULL UNIQUE,
    hostname       TEXT NOT NULL DEFAULT '',
    ip_addresses   TEXT NOT NULL DEFAULT '',
    mac_address    TEXT NOT NULL DEFAULT '',
    os_name        TEXT NOT NULL DEFAULT '',
    os_version     TEXT NOT NULL DEFAULT '',
    client_version TEXT NOT NULL DEFAULT '',
    token_hash     TEXT NOT NULL DEFAULT '',
    status         TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'disabled')),
    registered_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_seen_at   TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_machines_token_hash ON machines (token_hash) WHERE token_hash <> '';

CREATE TABLE IF NOT EXISTS machine_assignments (
    id           UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    machine_uuid UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    employee_id  VARCHAR(20) NOT NULL REFERENCES employees(employee_id) ON DELETE CASCADE,
    windows_user TEXT NOT NULL,
    windows_sid  TEXT NOT NULL DEFAULT '',
    status       TEXT NOT NULL DEFAULT 'pending'
                   CHECK (status IN ('pending', 'created', 'failed', 'removing', 'removed')),
    last_error   TEXT NOT NULL DEFAULT '',
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at   TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- One live assignment per employee per PC, and one live owner per Windows user name per PC.
CREATE UNIQUE INDEX IF NOT EXISTS idx_machine_assignments_live_employee
    ON machine_assignments (machine_uuid, employee_id) WHERE status <> 'removed';
CREATE UNIQUE INDEX IF NOT EXISTS idx_machine_assignments_live_user
    ON machine_assignments (machine_uuid, lower(windows_user)) WHERE status <> 'removed';
CREATE INDEX IF NOT EXISTS idx_machine_assignments_sid
    ON machine_assignments (machine_uuid, windows_sid) WHERE windows_sid <> '';
