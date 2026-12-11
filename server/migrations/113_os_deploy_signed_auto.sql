-- 113_os_deploy_signed_auto.sql
-- OS Deployment, part 2: Secure-Boot-friendly network boot (Microsoft's signed boot manager +
-- Windows Setup over TFTP, a small Alpha helper inside it) and optional auto-install.
--
-- os_deploy_settings.auto_install_until  while in the future, a NEW PC whose disk 0 is EMPTY is
--                                        approved automatically (no click). A disk with data is
--                                        never installed without an admin click.
-- os_deploy_pcs.disk_state / disk_bytes  what the helper found on disk 0: empty | data | none.

ALTER TABLE os_deploy_settings ADD COLUMN IF NOT EXISTS auto_install_until TIMESTAMPTZ NULL;

ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS disk_state TEXT NOT NULL DEFAULT ''
    CHECK (disk_state IN ('', 'empty', 'data', 'none'));
ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS disk_bytes BIGINT NOT NULL DEFAULT 0;
ALTER TABLE os_deploy_pcs ADD COLUMN IF NOT EXISTS auto_approved BOOLEAN NOT NULL DEFAULT FALSE;
