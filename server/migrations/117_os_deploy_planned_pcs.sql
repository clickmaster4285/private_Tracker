-- 117_os_deploy_planned_pcs.sql
-- OS Deployment: PCs added from an imported list (Excel/CSV: MAC, name, static IP, product key)
-- before they ever network-boot. boot_seen = FALSE until the PC asks to boot for the first time.

ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS boot_seen BOOLEAN NOT NULL DEFAULT TRUE;
