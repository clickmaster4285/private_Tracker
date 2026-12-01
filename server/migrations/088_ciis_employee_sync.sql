-- 088_ciis_employee_sync.sql
-- Employees can now come from CIIS (a separate system with its own database). Alpha pulls
-- CIIS's employee list over HTTPS and keeps its own copy here; the two databases are never linked.
--
-- source_system / source_id identify where an employee came from. NULL source_system = created
-- in Alpha (web form or Excel import), which is every row that existed before this migration.
-- The pair is the sync key: CIIS's own employee code can change or be blank, its row id cannot.

ALTER TABLE employees ADD COLUMN IF NOT EXISTS source_system  TEXT;
ALTER TABLE employees ADD COLUMN IF NOT EXISTS source_id      TEXT;
ALTER TABLE employees ADD COLUMN IF NOT EXISTS source_synced_at TIMESTAMPTZ;

CREATE UNIQUE INDEX IF NOT EXISTS uq_employees_source
    ON employees (source_system, source_id)
    WHERE source_system IS NOT NULL;

-- One row per sync run: what happened and why it failed, for support and the future sync page.
CREATE TABLE IF NOT EXISTS ciis_sync_runs (
    id            BIGSERIAL PRIMARY KEY,
    kind          TEXT NOT NULL DEFAULT 'employees',
    started_at    TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    finished_at   TIMESTAMPTZ,
    status        TEXT NOT NULL DEFAULT 'running'
                  CHECK (status IN ('running', 'ok', 'partial', 'failed')),
    received      INT NOT NULL DEFAULT 0,
    created       INT NOT NULL DEFAULT 0,
    updated       INT NOT NULL DEFAULT 0,
    unchanged     INT NOT NULL DEFAULT 0,
    deactivated   INT NOT NULL DEFAULT 0,
    skipped       INT NOT NULL DEFAULT 0,
    error         TEXT NOT NULL DEFAULT '',
    skipped_detail JSONB NOT NULL DEFAULT '[]'::jsonb
);

CREATE INDEX IF NOT EXISTS idx_ciis_sync_runs_started ON ciis_sync_runs (kind, started_at DESC);
