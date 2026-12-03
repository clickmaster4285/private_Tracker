-- 097_web_sessions.sql
-- One row per web-dashboard browser login ("session").
--
-- Before this, a login was only a chain of rotating refresh_tokens rows and the 15-minute
-- access JWT was never checked against the database, so an admin could neither list who is
-- logged in nor log someone out immediately.
--
-- Now:
--   * login creates a web_sessions row; the access JWT carries its id (claim "sid");
--   * every refresh token row belongs to one session (refresh_tokens.session_id);
--   * every JWT-protected request checks the session is live (not revoked, not expired,
--     user active) — Redis-cached, so normally no DB hit;
--   * revoking a session (admin "Log out", user logout, user suspended/deleted) also
--     revokes its refresh tokens and pushes {"type":"logged_out"} to the open browser tab.
--
-- Sign-ins made before this migration have no session and must log in again: their
-- refresh tokens are revoked below, and access tokens without "sid" are refused.

CREATE TABLE IF NOT EXISTS web_sessions (
    id             UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    user_id        UUID NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    ip_address     TEXT NOT NULL DEFAULT '',
    user_agent     TEXT NOT NULL DEFAULT '',
    created_at     TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_seen_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    expires_at     TIMESTAMPTZ NOT NULL,
    revoked_at     TIMESTAMPTZ,
    revoked_by     UUID REFERENCES users(id) ON DELETE SET NULL,
    revoke_reason  TEXT
);

CREATE INDEX IF NOT EXISTS idx_web_sessions_user_id ON web_sessions(user_id);
CREATE INDEX IF NOT EXISTS idx_web_sessions_live
    ON web_sessions(last_seen_at DESC) WHERE revoked_at IS NULL;

ALTER TABLE refresh_tokens
    ADD COLUMN IF NOT EXISTS session_id UUID REFERENCES web_sessions(id) ON DELETE CASCADE;
CREATE INDEX IF NOT EXISTS idx_refresh_tokens_session_id ON refresh_tokens(session_id);

-- Pre-session logins cannot be listed or revoked individually: end them.
UPDATE refresh_tokens SET revoked_at = NOW()
 WHERE session_id IS NULL AND revoked_at IS NULL;
