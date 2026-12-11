-- 115_backup_drives_import.sql
-- PC Backup, part 2.
--
-- 1. Drive choice per PC (like Windows Backup): each PC reports its internal drives (letter, label,
--    file system, size, free space, system drive); an admin ticks the drives to back up on the web.
--      machine_backups.drives_available  JSON array the PC last reported
--      machine_backups.drives_reported_at
--      machine_backups.drives_selected   NULL = not chosen yet → the PC does NOT back up until an
--                                        admin picks drives; '{}' = nothing; else roots like 'C:\'.
--
-- 2. Import a backup onto ANOTHER PC (Windows reinstalled → the PC registers as a new machine, its
--    old backup still belongs to the old record). Restoring creates a one-time grant: the target
--    PC may READ the source PC's repository (GET / HEAD only, never write) until the grant expires.
--      backup_import_grants  token_hash = sha256 hex of the random token in the import URL.

ALTER TABLE machine_backups ADD COLUMN IF NOT EXISTS drives_available JSONB NOT NULL DEFAULT '[]'::jsonb;
ALTER TABLE machine_backups ADD COLUMN IF NOT EXISTS drives_reported_at TIMESTAMPTZ NULL;
ALTER TABLE machine_backups ADD COLUMN IF NOT EXISTS drives_selected TEXT[] NULL;

-- A PC that already has a good backup keeps backing up the same drives (no gap after deploy).
UPDATE machine_backups b
SET drives_selected = string_to_array(s.drives, ' ')
FROM (SELECT DISTINCT ON (machine_uuid) machine_uuid, drives FROM backup_snapshots
      WHERE status IN ('ok', 'partial') AND drives <> '' ORDER BY machine_uuid, ended_at DESC) s
WHERE s.machine_uuid = b.machine_uuid AND b.drives_selected IS NULL;

CREATE TABLE IF NOT EXISTS backup_import_grants (
    token_hash      TEXT PRIMARY KEY,
    source_machine  UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    target_machine  UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    expires_at      TIMESTAMPTZ NOT NULL,
    created_by      UUID NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_backup_import_grants_expires ON backup_import_grants (expires_at);
