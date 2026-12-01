-- 091_dlp_rule_sets.sql
-- Per-employee / per-PC DLP rule sets.
--
-- Nothing is blocked by default. An admin creates named rule sets (switches + own allowed
-- websites + own allowed apps) and attaches them to employees and/or PCs. When a PC pulls
-- its policy the server picks, in order:
--   1. the rule set of the employee signed in on that PC,
--   2. else the rule set of the PC itself (machines, migration 090),
--   3. else the organisation defaults (Settings → Runtime Policies, all off by default).
-- The chosen set is laid over the published bundle for that one device (own hash).
--
-- switches     JSON object of booleans, keys = bundle clientFlags names
--              (usbBlock, networkLockdown, appBlock, webBlock, …). Missing key = off.
-- allow_hosts  websites allowed while internet lockdown is on.
-- allow_apps   JSON array of {path|publisher|product|sha256} allowed while app blocking is on.

CREATE TABLE IF NOT EXISTS dlp_rule_sets (
    id          SERIAL PRIMARY KEY,
    name        TEXT NOT NULL,
    description TEXT NOT NULL DEFAULT '',
    switches    JSONB NOT NULL DEFAULT '{}'::jsonb,
    allow_hosts TEXT[] NOT NULL DEFAULT ARRAY[]::text[],
    allow_apps  JSONB NOT NULL DEFAULT '[]'::jsonb,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE UNIQUE INDEX IF NOT EXISTS idx_dlp_rule_sets_name ON dlp_rule_sets (lower(name));

ALTER TABLE employees ADD COLUMN IF NOT EXISTS dlp_rule_set_id INT
    REFERENCES dlp_rule_sets(id) ON DELETE SET NULL;
ALTER TABLE machines ADD COLUMN IF NOT EXISTS dlp_rule_set_id INT
    REFERENCES dlp_rule_sets(id) ON DELETE SET NULL;
