-- Migration 132: real admin audit trail.
-- One row per admin action taken through the console API (create / update / delete /
-- unlock / export / download …). Sign-ins stay in auth_login_events (migration 129);
-- the Audit Log page shows both together.
--
-- Append-only: UPDATE and DELETE are refused by a trigger, so nothing going through the app
-- can rewrite history. (A database superuser
-- can still drop the trigger; protect the DB account accordingly.)

CREATE TABLE IF NOT EXISTS audit_log (
    id           BIGSERIAL PRIMARY KEY,
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    user_id      UUID,  -- no FK: deleting a user must not rewrite (UPDATE) audit rows
    actor_email  TEXT NOT NULL DEFAULT '',
    actor_name   TEXT NOT NULL DEFAULT '',
    session_id   TEXT NOT NULL DEFAULT '',
    ip_address   TEXT NOT NULL DEFAULT '',
    user_agent   TEXT NOT NULL DEFAULT '',
    category     TEXT NOT NULL DEFAULT '',   -- e.g. machines, dlp, screen-guard
    action       TEXT NOT NULL DEFAULT '',   -- create | update | delete | export | download | view | action
    method       TEXT NOT NULL DEFAULT '',
    route        TEXT NOT NULL DEFAULT '',   -- route template, e.g. /api/v1/machines/:id
    path         TEXT NOT NULL DEFAULT '',   -- concrete path that was called
    target       TEXT NOT NULL DEFAULT '',   -- route params, e.g. id=1234
    status       INT  NOT NULL DEFAULT 0,
    result       TEXT NOT NULL DEFAULT '',   -- success | failure
    latency_ms   INT  NOT NULL DEFAULT 0
);

CREATE INDEX IF NOT EXISTS idx_audit_log_time     ON audit_log(created_at DESC, id DESC);
CREATE INDEX IF NOT EXISTS idx_audit_log_user     ON audit_log(user_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_audit_log_category ON audit_log(category, created_at DESC);

CREATE OR REPLACE FUNCTION audit_log_block_change() RETURNS trigger AS $$
BEGIN
    RAISE EXCEPTION 'audit_log is append-only';
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS audit_log_no_update ON audit_log;
CREATE TRIGGER audit_log_no_update BEFORE UPDATE OR DELETE ON audit_log
    FOR EACH ROW EXECUTE FUNCTION audit_log_block_change();

DROP TRIGGER IF EXISTS audit_log_no_truncate ON audit_log;
CREATE TRIGGER audit_log_no_truncate BEFORE TRUNCATE ON audit_log
    FOR EACH STATEMENT EXECUTE FUNCTION audit_log_block_change();
