-- 129_login_security.sql
-- Stronger sign-in to the web console:
--   * second factor: a 6-digit code from a phone authenticator app (works with no internet)
--     plus one-time recovery codes;
--   * console-only: sign-in allowed only from listed PCs / networks;
--   * automatic sign-out: after a time with nobody at the keyboard, and after a maximum
--     session length;
--   * lock after repeated wrong passwords / codes;
--   * a log of every sign-in attempt.

-- One row of settings for the whole installation.
CREATE TABLE IF NOT EXISTS auth_security_settings (
    id                 BOOLEAN PRIMARY KEY DEFAULT TRUE CHECK (id),
    require_2fa        BOOLEAN NOT NULL DEFAULT FALSE,
    idle_minutes       INT NOT NULL DEFAULT 30  CHECK (idle_minutes = 0 OR idle_minutes BETWEEN 2 AND 1440),
    max_session_hours  INT NOT NULL DEFAULT 12  CHECK (max_session_hours BETWEEN 0 AND 720),
    console_only       BOOLEAN NOT NULL DEFAULT FALSE,
    max_failed_logins  INT NOT NULL DEFAULT 5   CHECK (max_failed_logins = 0 OR max_failed_logins BETWEEN 3 AND 50),
    lockout_minutes    INT NOT NULL DEFAULT 15  CHECK (lockout_minutes BETWEEN 1 AND 1440),
    updated_at         TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_by         UUID REFERENCES users(id) ON DELETE SET NULL
);
INSERT INTO auth_security_settings (id) VALUES (TRUE) ON CONFLICT (id) DO NOTHING;

-- PCs / networks that may sign in while console_only is on ("10.60.10.21" or "10.60.10.0/24").
CREATE TABLE IF NOT EXISTS auth_allowed_networks (
    network     TEXT PRIMARY KEY,
    label       TEXT NOT NULL DEFAULT '',
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- A user's authenticator secret, sealed (AES-GCM). A row exists only once the user has
-- proved a working code. last_step = the newest 30-second step already used (no replay).
CREATE TABLE IF NOT EXISTS user_two_factor (
    user_id       UUID PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
    secret_enc    BYTEA NOT NULL,
    secret_nonce  BYTEA NOT NULL,
    last_step     BIGINT NOT NULL DEFAULT 0,
    enabled_at    TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- One-time recovery codes (only their SHA-256 is stored).
CREATE TABLE IF NOT EXISTS user_recovery_codes (
    user_id    UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    code_hash  TEXT NOT NULL,
    used_at    TIMESTAMPTZ,
    PRIMARY KEY (user_id, code_hash)
);

-- Wrong-attempt counter and lock.
ALTER TABLE users ADD COLUMN IF NOT EXISTS failed_logins INT NOT NULL DEFAULT 0;
ALTER TABLE users ADD COLUMN IF NOT EXISTS locked_until  TIMESTAMPTZ;

-- last_active_at = last time a PERSON used the console in this session (mouse / keyboard,
-- reported by the browser). last_seen_at keeps meaning "last request", which background
-- refreshes of an unattended page also produce.
ALTER TABLE web_sessions ADD COLUMN IF NOT EXISTS last_active_at TIMESTAMPTZ NOT NULL DEFAULT NOW();
ALTER TABLE web_sessions ADD COLUMN IF NOT EXISTS two_factor     BOOLEAN NOT NULL DEFAULT FALSE;

-- Every sign-in attempt.
CREATE TABLE IF NOT EXISTS auth_login_events (
    id          BIGSERIAL PRIMARY KEY,
    user_id     UUID REFERENCES users(id) ON DELETE SET NULL,
    email       TEXT NOT NULL DEFAULT '',
    ip_address  TEXT NOT NULL DEFAULT '',
    user_agent  TEXT NOT NULL DEFAULT '',
    result      TEXT NOT NULL,
    detail      TEXT NOT NULL DEFAULT '',
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_auth_login_events_time ON auth_login_events(created_at DESC, id DESC);
CREATE INDEX IF NOT EXISTS idx_auth_login_events_user ON auth_login_events(user_id, created_at DESC);
