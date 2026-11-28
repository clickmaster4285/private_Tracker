-- Org-wide runtime feature flags controlled from the web Settings → Tracking page.
-- Published into each DLP policy bundle as clientFlags (immutable per version).
-- Single-row table (id = 1). Env remains deploy-time default / emergency floor for hybrid keys.

CREATE TABLE IF NOT EXISTS org_runtime_settings (
    id                      INTEGER PRIMARY KEY DEFAULT 1 CHECK (id = 1),
    -- Frontend policies (fleet)
    usb_block               BOOLEAN NOT NULL DEFAULT TRUE,
    file_transfer_block     BOOLEAN NOT NULL DEFAULT TRUE,
    network_lockdown        BOOLEAN NOT NULL DEFAULT TRUE,
    app_block               BOOLEAN NOT NULL DEFAULT TRUE,
    face_verify             BOOLEAN NOT NULL DEFAULT TRUE,
    screen_guard            BOOLEAN NOT NULL DEFAULT TRUE,
    webcam                  BOOLEAN NOT NULL DEFAULT TRUE,
    screenshots             BOOLEAN NOT NULL DEFAULT TRUE,
    live_stream             BOOLEAN NOT NULL DEFAULT TRUE,
    antivirus               BOOLEAN NOT NULL DEFAULT TRUE,
    camera_gate             BOOLEAN NOT NULL DEFAULT TRUE,
    login_reboot            BOOLEAN NOT NULL DEFAULT TRUE,
    logon_hours             BOOLEAN NOT NULL DEFAULT TRUE,
    policy_gate             BOOLEAN NOT NULL DEFAULT TRUE,
    -- Hybrid masters (AND with local env kill-switch)
    dlp_enabled             BOOLEAN NOT NULL DEFAULT TRUE,
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_by              UUID NULL REFERENCES users(id) ON DELETE SET NULL
);

INSERT INTO org_runtime_settings (id) VALUES (1)
ON CONFLICT (id) DO NOTHING;

-- Immutable snapshot of clientFlags per published policy version.
CREATE TABLE IF NOT EXISTS dlp_policy_client_flags (
    policy_version          BIGINT PRIMARY KEY REFERENCES dlp_policy_versions(version) ON DELETE CASCADE,
    usb_block               BOOLEAN NOT NULL,
    file_transfer_block     BOOLEAN NOT NULL,
    network_lockdown        BOOLEAN NOT NULL,
    app_block               BOOLEAN NOT NULL,
    face_verify             BOOLEAN NOT NULL,
    screen_guard            BOOLEAN NOT NULL,
    webcam                  BOOLEAN NOT NULL,
    screenshots             BOOLEAN NOT NULL,
    live_stream             BOOLEAN NOT NULL,
    antivirus               BOOLEAN NOT NULL,
    camera_gate             BOOLEAN NOT NULL,
    login_reboot            BOOLEAN NOT NULL,
    logon_hours             BOOLEAN NOT NULL,
    policy_gate             BOOLEAN NOT NULL,
    dlp_enabled             BOOLEAN NOT NULL
);
