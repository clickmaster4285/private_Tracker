-- 116_os_deploy_keys_static_ip.sql
-- OS Deployment, part 3: a pool of Windows product keys (one per PC) and a static IP per PC.
--
-- os_deploy_keys              keys uploaded by the admin. A key is given to one PC only:
--                             pc_id = the PC it is assigned to (by hand, or automatically from the
--                             pool when Windows Setup asks for its answer file); used_at = when
--                             Windows Setup received it. A used key is never handed out again,
--                             even if its PC is removed from the list.
-- os_deploy_pcs.static_ip     IPv4 the PC switches to at the end of setup ('' = keep DHCP).
-- os_deploy_settings.static_* subnet prefix / gateway / DNS used with every static IP.

CREATE TABLE IF NOT EXISTS os_deploy_keys (
    id          BIGSERIAL PRIMARY KEY,
    product_key TEXT NOT NULL UNIQUE CHECK (product_key ~ '^([A-Z0-9]{5}-){4}[A-Z0-9]{5}$'),
    label       TEXT NOT NULL DEFAULT '',
    pc_id       BIGINT NULL UNIQUE REFERENCES os_deploy_pcs(id) ON DELETE SET NULL,
    used_at     TIMESTAMPTZ NULL,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS idx_os_deploy_keys_free ON os_deploy_keys (id) WHERE pc_id IS NULL AND used_at IS NULL;

ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS static_ip TEXT NOT NULL DEFAULT '';
CREATE UNIQUE INDEX IF NOT EXISTS uq_os_deploy_pcs_static_ip ON os_deploy_pcs (static_ip) WHERE static_ip <> '';

ALTER TABLE os_deploy_settings ADD COLUMN IF NOT EXISTS static_prefix  SMALLINT NOT NULL DEFAULT 24
    CHECK (static_prefix BETWEEN 8 AND 30);
ALTER TABLE os_deploy_settings ADD COLUMN IF NOT EXISTS static_gateway TEXT NOT NULL DEFAULT '';
ALTER TABLE os_deploy_settings ADD COLUMN IF NOT EXISTS static_dns     TEXT NOT NULL DEFAULT '';
