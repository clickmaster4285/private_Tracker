-- 108_pc_backups.sql
-- PC Backup: every X days each PC's DlpService backs up all fixed partitions (minus OS / junk
-- folders) with restic through VSS into a per-PC repository on this server (BACKUP_DIR/<machine
-- uuid>). After the first run only changed chunks are uploaded (restic dedup = incremental), but
-- every snapshot restores as a full point-in-time copy.
--
-- org_backup_settings  single row: on/off, interval, retention, exclude patterns (web /backups).
-- machine_backups      one row per PC: sealed repo password (AES-GCM, CCTV/JWT key) + last run.
-- backup_snapshots     one row per finished run reported by the PC.
-- machine_commands     + backup_now / backup_restore (restore params ride in `secret` as JSON,
--                      wiped when handed to the PC like every other command secret).

CREATE TABLE IF NOT EXISTS org_backup_settings (
    id             SMALLINT PRIMARY KEY DEFAULT 1 CHECK (id = 1),
    enabled        BOOLEAN NOT NULL DEFAULT FALSE,
    interval_days  INTEGER NOT NULL DEFAULT 7 CHECK (interval_days BETWEEN 1 AND 365),
    keep_last      INTEGER NOT NULL DEFAULT 12 CHECK (keep_last BETWEEN 1 AND 1000),
    upload_kbps    INTEGER NOT NULL DEFAULT 0 CHECK (upload_kbps >= 0), -- 0 = no limit
    excludes       TEXT[]  NOT NULL DEFAULT ARRAY[
        'C:\Windows',
        'pagefile.sys', 'hiberfil.sys', 'swapfile.sys', 'DumpStack.log.tmp',
        '$Recycle.Bin', 'System Volume Information', '$WinREAgent', 'Config.Msi',
        'C:\ProgramData\AlphaAITracker',
        'AppData\Local\Temp',
        'AppData\Local\Microsoft\Windows\INetCache',
        'Cache_Data', 'cache2', 'Code Cache', 'GPUCache', 'Service Worker\CacheStorage',
        'node_modules\.cache'
    ]::TEXT[],
    updated_at     TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_by     UUID NULL
);
INSERT INTO org_backup_settings (id) VALUES (1) ON CONFLICT DO NOTHING;

CREATE TABLE IF NOT EXISTS machine_backups (
    machine_uuid     UUID PRIMARY KEY REFERENCES machines(id) ON DELETE CASCADE,
    repo_password    BYTEA NOT NULL,
    repo_nonce       BYTEA NOT NULL,
    repo_ready       BOOLEAN NOT NULL DEFAULT FALSE,
    last_attempt_at  TIMESTAMPTZ NULL,
    last_backup_at   TIMESTAMPTZ NULL,   -- last SUCCESSFUL run
    last_status      TEXT NOT NULL DEFAULT 'never'
                       CHECK (last_status IN ('never', 'running', 'ok', 'partial', 'failed')),
    last_error       TEXT NOT NULL DEFAULT '',
    last_snapshot_id TEXT NOT NULL DEFAULT '',
    total_bytes      BIGINT NOT NULL DEFAULT 0,  -- size of the last snapshot (all files)
    repo_bytes       BIGINT NOT NULL DEFAULT 0,  -- disk used by the repository on the server
    created_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at       TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS backup_snapshots (
    id              BIGSERIAL PRIMARY KEY,
    machine_uuid    UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    snapshot_id     TEXT NOT NULL,
    status          TEXT NOT NULL CHECK (status IN ('ok', 'partial', 'failed')),
    started_at      TIMESTAMPTZ NOT NULL,
    ended_at        TIMESTAMPTZ NOT NULL,
    files_new       BIGINT NOT NULL DEFAULT 0,
    files_changed   BIGINT NOT NULL DEFAULT 0,
    files_total     BIGINT NOT NULL DEFAULT 0,
    bytes_added     BIGINT NOT NULL DEFAULT 0,   -- new data uploaded this run (the increment)
    bytes_total     BIGINT NOT NULL DEFAULT 0,   -- size of everything in this snapshot
    errors          INTEGER NOT NULL DEFAULT 0,  -- files restic could not read
    drives          TEXT NOT NULL DEFAULT '',
    error           TEXT NOT NULL DEFAULT '',
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_backup_snapshots_machine ON backup_snapshots (machine_uuid, ended_at DESC);

ALTER TABLE machine_commands DROP CONSTRAINT IF EXISTS machine_commands_kind_check;
ALTER TABLE machine_commands
    ADD CONSTRAINT machine_commands_kind_check
    CHECK (kind IN ('set_password', 'uninstall', 'backup_now', 'backup_restore'));
