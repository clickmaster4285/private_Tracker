-- 102_runtime_port_block.sql
-- Port Control on/off moves from each PC's service.env (ALPHA_DLP_PORT_BLOCK) to the web
-- (Settings → Runtime Policies). Before, the org bundle never sent portBlock, so a PC whose
-- installer was baked with ALPHA_DLP_PORT_BLOCK=false never applied any device block from
-- Device Specs → Ports (lab PC: mouse "blocked" on the web, still working on the PC).
--   port_block TRUE  = PCs apply the device blocks set on /device-specs/ports.
--   port_block FALSE = no device is disabled; earlier blocks are lifted.
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS port_block BOOLEAN NOT NULL DEFAULT TRUE;

-- Snapshot per published version. NULL = published before this column existed: the bundle
-- omits portBlock and the PC keeps its local switch (old behaviour).
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS port_block BOOLEAN NULL;
