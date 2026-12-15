-- 125: Per-PC client certificates (device identity / mTLS).
--
-- Each tracker enrols once and gets a certificate signed by the server's own "Alpha Device CA".
-- The private key never leaves the PC. Later, nginx verifies the client cert on every connection
-- so a rogue device without a signed cert + matching key cannot pose as a seat. Phase 1 (this
-- migration) only issues + records certs; enforcement is switched on later (DEVICE_MTLS_MODE).

-- The CA itself: one row. The private key is AES-GCM sealed with the backup/CCTV/JWT key.
CREATE TABLE IF NOT EXISTS device_ca (
    id          INT PRIMARY KEY DEFAULT 1 CHECK (id = 1),
    cert_pem    TEXT  NOT NULL,
    key_ct      BYTEA NOT NULL,
    key_nonce   BYTEA NOT NULL,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- One row per certificate issued to a PC (history kept; current = newest not revoked, not expired).
CREATE TABLE IF NOT EXISTS device_certs (
    id           UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    machine_uuid UUID NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    serial       TEXT NOT NULL UNIQUE,
    fingerprint  TEXT NOT NULL,          -- sha256 hex of the DER certificate
    subject      TEXT NOT NULL DEFAULT '',
    not_before   TIMESTAMPTZ NOT NULL,
    not_after    TIMESTAMPTZ NOT NULL,
    revoked_at   TIMESTAMPTZ NULL,
    revoked_by   TEXT NOT NULL DEFAULT '',
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_device_certs_machine ON device_certs (machine_uuid);
CREATE INDEX IF NOT EXISTS idx_device_certs_fp_live ON device_certs (fingerprint) WHERE revoked_at IS NULL;
