-- 096_runtime_download_upload_block.sql
-- Runtime Policies replaces the DLP Rules page: "File transfer blocking" (which needed a separate
-- file_download / file_upload DLP rule) becomes two switches the PC follows on its own:
--   download_block : block every download in Chrome / Edge / Brave
--   upload_block   : disable the "Choose file" box in Chrome / Edge / Brave
-- Start values = what the PCs enforce today (file transfer switch on AND an enabled block rule).
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS download_block BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE org_runtime_settings ADD COLUMN IF NOT EXISTS upload_block   BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS download_block BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS upload_block   BOOLEAN NOT NULL DEFAULT FALSE;

UPDATE org_runtime_settings s SET
    download_block = s.file_transfer_block AND EXISTS (
        SELECT 1 FROM dlp_rules r WHERE r.trigger = 'file_download' AND r.enabled
          AND r.deleted_at IS NULL AND r.action IN ('block', 'alert_block')),
    upload_block = s.file_transfer_block AND EXISTS (
        SELECT 1 FROM dlp_rules r WHERE r.trigger = 'file_upload' AND r.enabled
          AND r.deleted_at IS NULL AND r.action IN ('block', 'alert_block'))
WHERE s.id = 1;

-- Rule sets (per employee / PC): the old "fileTransferBlock" switch becomes both new switches.
UPDATE dlp_rule_sets
   SET switches = (switches - 'fileTransferBlock')
                  || jsonb_build_object('downloadBlock', true, 'uploadBlock', true)
 WHERE (switches ->> 'fileTransferBlock')::boolean IS TRUE;
