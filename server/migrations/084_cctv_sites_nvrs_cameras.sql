-- CCTV: sites → NVRs → cameras. The server itself connects to each camera over RTSP
-- (connection test, channel scan, periodic health sweep). Credentials are sealed with
-- AES-256-GCM (CCTV_CREDENTIAL_KEY, else JWT_SECRET) and never returned by the API.
-- Every row soft-deletes (deleted_at); deleting a site / NVR soft-deletes its children.

CREATE TABLE IF NOT EXISTS cctv_sites (
    id          BIGSERIAL PRIMARY KEY,
    name        TEXT        NOT NULL,
    address     TEXT        NOT NULL DEFAULT '',
    timezone    TEXT        NOT NULL DEFAULT '',
    notes       TEXT        NOT NULL DEFAULT '',
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    deleted_at  TIMESTAMPTZ
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_cctv_sites_name
    ON cctv_sites (LOWER(name)) WHERE deleted_at IS NULL;

CREATE TABLE IF NOT EXISTS cctv_nvrs (
    id                  BIGSERIAL PRIMARY KEY,
    site_id             BIGINT      NOT NULL REFERENCES cctv_sites(id) ON DELETE CASCADE,
    name                TEXT        NOT NULL,
    vendor              TEXT        NOT NULL DEFAULT 'generic'
                        CHECK (vendor IN ('hikvision', 'dahua', 'uniview', 'generic')),
    host                TEXT        NOT NULL,
    rtsp_port           INT         NOT NULL DEFAULT 554 CHECK (rtsp_port BETWEEN 1 AND 65535),
    http_port           INT         NOT NULL DEFAULT 80  CHECK (http_port BETWEEN 1 AND 65535),
    username            TEXT        NOT NULL DEFAULT '',
    password_ciphertext BYTEA,
    password_nonce      BYTEA,
    channel_count       INT         NOT NULL DEFAULT 16 CHECK (channel_count BETWEEN 1 AND 256),
    -- generic vendor only: path with {channel} {subtype} {streamno} placeholders.
    path_template       TEXT        NOT NULL DEFAULT '',
    transport           TEXT        NOT NULL DEFAULT 'tcp' CHECK (transport IN ('tcp', 'udp')),
    enabled             BOOLEAN     NOT NULL DEFAULT TRUE,
    status              TEXT        NOT NULL DEFAULT 'unknown',
    last_checked_at     TIMESTAMPTZ,
    last_error          TEXT        NOT NULL DEFAULT '',
    notes               TEXT        NOT NULL DEFAULT '',
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    deleted_at          TIMESTAMPTZ
);

CREATE INDEX IF NOT EXISTS idx_cctv_nvrs_site
    ON cctv_nvrs (site_id) WHERE deleted_at IS NULL;

CREATE TABLE IF NOT EXISTS cctv_cameras (
    id                  BIGSERIAL PRIMARY KEY,
    nvr_id              BIGINT      NOT NULL REFERENCES cctv_nvrs(id) ON DELETE CASCADE,
    name                TEXT        NOT NULL,
    channel             INT         NOT NULL CHECK (channel BETWEEN 1 AND 256),
    stream              TEXT        NOT NULL DEFAULT 'main' CHECK (stream IN ('main', 'sub')),
    -- Full rtsp:// URL used instead of the NVR template (userinfo stripped; creds below).
    rtsp_url_override   TEXT        NOT NULL DEFAULT '',
    username            TEXT        NOT NULL DEFAULT '',
    password_ciphertext BYTEA,
    password_nonce      BYTEA,
    enabled             BOOLEAN     NOT NULL DEFAULT TRUE,
    status              TEXT        NOT NULL DEFAULT 'unknown',
    codec               TEXT        NOT NULL DEFAULT '',
    audio_codec         TEXT        NOT NULL DEFAULT '',
    last_latency_ms     INT,
    last_checked_at     TIMESTAMPTZ,
    last_error          TEXT        NOT NULL DEFAULT '',
    notes               TEXT        NOT NULL DEFAULT '',
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    deleted_at          TIMESTAMPTZ
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_cctv_cameras_channel
    ON cctv_cameras (nvr_id, channel, stream) WHERE deleted_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_cctv_cameras_status
    ON cctv_cameras (status) WHERE deleted_at IS NULL;
