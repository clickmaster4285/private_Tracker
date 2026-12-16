-- 127: Offline Windows + Microsoft Defender update source.
--
-- The PCs have no internet, so Windows Update and Defender's own definition download never work.
-- An administrator drops Microsoft's update files into the server's updates folder (OS_UPDATES_DIR):
--   defender\mpam-fe.exe              Defender definitions (full package)
--   windows\[<build>\]*.msu           Windows updates (optional sub-folder = Windows build number)
-- Each PC's service downloads them with its machine token, installs them and reports here.

-- One row per PC: what it runs and how far it is with the files on the server.
CREATE TABLE IF NOT EXISTS machine_os_update_status (
    machine_uuid          UUID PRIMARY KEY REFERENCES machines(id) ON DELETE CASCADE,
    os_version            TEXT NOT NULL DEFAULT '',   -- "10.0.19045.5247"
    os_build              TEXT NOT NULL DEFAULT '',   -- "19045"
    arch                  TEXT NOT NULL DEFAULT '',   -- x64 | x86 | arm64
    signature_version     TEXT NOT NULL DEFAULT '',   -- Defender definitions on the PC now
    signature_updated_at  TIMESTAMPTZ NULL,
    defender_sha          TEXT NOT NULL DEFAULT '',   -- SHA-256 of the last definition package installed
    defender_installed_at TIMESTAMPTZ NULL,
    source_rev            TEXT NOT NULL DEFAULT '',   -- server file-set revision the PC last worked through
    pending_updates       INT  NOT NULL DEFAULT 0,    -- files offered to this PC and not finished yet
    failed_updates        INT  NOT NULL DEFAULT 0,
    pending_reboot        BOOLEAN NOT NULL DEFAULT FALSE,
    last_error            TEXT NOT NULL DEFAULT '',
    reported_at           TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- One row per PC per update file it handled (file = its SHA-256, so a replaced file is a new row).
CREATE TABLE IF NOT EXISTS machine_os_update_installs (
    machine_uuid UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    file_sha     TEXT NOT NULL,
    file_name    TEXT NOT NULL DEFAULT '',
    kind         TEXT NOT NULL DEFAULT 'windows' CHECK (kind IN ('windows', 'defender')),
    kb           TEXT NOT NULL DEFAULT '',
    -- installed | already_installed | not_applicable | failed
    result       TEXT NOT NULL DEFAULT '',
    exit_code    BIGINT NOT NULL DEFAULT 0,
    detail       TEXT NOT NULL DEFAULT '',
    updated_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (machine_uuid, file_sha)
);

CREATE INDEX IF NOT EXISTS idx_machine_os_update_installs_time
    ON machine_os_update_installs (machine_uuid, updated_at DESC);
