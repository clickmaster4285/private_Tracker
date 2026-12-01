-- 093_machine_pc_status.sql
-- "Status on the PC" reported by the DlpService on every change: who is at the screen
-- (and whether that is an Alpha employee account), in which sessions the tracker runs,
-- whether an update is in progress, and the last automatic sign-in attempt + result.
-- Lets an admin see why a PC is not tracking without running anything on the PC.
ALTER TABLE machines ADD COLUMN IF NOT EXISTS pc_status JSONB NOT NULL DEFAULT '{}'::jsonb;
