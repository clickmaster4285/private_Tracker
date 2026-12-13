-- 118_os_deploy_driver_status.sql
-- OS Deployment: live progress of the vendor driver packages a new PC installs on its first start.
-- SetupComplete.cmd reports before and after each package (GET /api/v1/pxe/r/:token?status=drivers…).

ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS drivers_total      INT  NOT NULL DEFAULT 0;
ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS drivers_done       INT  NOT NULL DEFAULT 0;
ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS drivers_current    TEXT NOT NULL DEFAULT '';
ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS drivers_failed     TEXT NOT NULL DEFAULT ''; -- "name:code,name:code"
ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS drivers_updated_at TIMESTAMPTZ NULL;
