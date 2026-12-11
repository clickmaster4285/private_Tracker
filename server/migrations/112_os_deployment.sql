-- 112_os_deployment.sql
-- OS Deployment: new PCs with an empty disk network-boot (PXE) from this server and get Windows
-- installed unattended, then the Alpha tracker.
--
-- os_deploy_settings  single row: network boot on/off (default OFF), local admin account (password
--                     sealed AES-GCM with the backup / CCTV / JWT key), computer-name prefix,
--                     Windows edition, time zone, optional product key.
-- os_deploy_pcs       one row per network card that asked to boot. Status flow:
--                     waiting → (admin clicks Install) approved → installing (boot.wim sent)
--                     → windows_ready (Windows reached the network) → installed (tracker installed)
--                     ignored = never answered again; failed = reported by the PC.
--                     Only approved PCs ever receive the installer; PCs already known to the
--                     tracker (machines / device_hardware_info MAC) are never answered at all.

CREATE TABLE IF NOT EXISTS os_deploy_settings (
    id               SMALLINT PRIMARY KEY DEFAULT 1 CHECK (id = 1),
    enabled          BOOLEAN NOT NULL DEFAULT FALSE,
    admin_user       TEXT NOT NULL DEFAULT 'CAUAdmin',
    admin_password   BYTEA NULL,
    admin_nonce      BYTEA NULL,
    computer_prefix  TEXT NOT NULL DEFAULT 'CAU',
    edition          TEXT NOT NULL DEFAULT 'Windows 11 Pro',
    product_key      TEXT NOT NULL DEFAULT '',
    timezone         TEXT NOT NULL DEFAULT 'Pakistan Standard Time',
    install_tracker  BOOLEAN NOT NULL DEFAULT TRUE,
    updated_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_by       UUID NULL
);
INSERT INTO os_deploy_settings (id) VALUES (1) ON CONFLICT DO NOTHING;

CREATE TABLE IF NOT EXISTS os_deploy_pcs (
    id                  BIGSERIAL PRIMARY KEY,
    mac                 TEXT NOT NULL UNIQUE,          -- 12 lowercase hex digits, no separators
    platform            TEXT NOT NULL DEFAULT ''       -- 'efi' | 'pcbios' | ''
                          CHECK (platform IN ('', 'efi', 'pcbios')),
    manufacturer        TEXT NOT NULL DEFAULT '',
    product             TEXT NOT NULL DEFAULT '',
    serial              TEXT NOT NULL DEFAULT '',
    ip                  TEXT NOT NULL DEFAULT '',
    hostname            TEXT NOT NULL DEFAULT '',      -- computer name to give Windows ('' = prefix + MAC)
    status              TEXT NOT NULL DEFAULT 'waiting'
                          CHECK (status IN ('waiting', 'approved', 'installing', 'windows_ready',
                                            'installed', 'failed', 'ignored')),
    stage               TEXT NOT NULL DEFAULT 'dhcp'   -- furthest step seen: dhcp | tftp | ipxe | winpe | windows | tracker
                          CHECK (stage IN ('dhcp', 'tftp', 'ipxe', 'winpe', 'windows', 'tracker')),
    token               TEXT NOT NULL DEFAULT '',      -- per-install secret in every file URL
    last_error          TEXT NOT NULL DEFAULT '',
    first_seen_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_seen_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    approved_at         TIMESTAMPTZ NULL,
    approved_by         UUID NULL,
    install_started_at  TIMESTAMPTZ NULL,
    installed_at        TIMESTAMPTZ NULL,
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_os_deploy_pcs_status ON os_deploy_pcs (status, last_seen_at DESC);
CREATE INDEX IF NOT EXISTS idx_os_deploy_pcs_token ON os_deploy_pcs (token) WHERE token <> '';
