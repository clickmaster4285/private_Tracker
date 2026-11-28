-- CCTV forms simplified. NVRs: the server always uses RTSP port 554 over TCP and every NVR
-- is checked, so port / channel count / transport / enabled / generic path template go.
-- The vendor column stays but is no longer typed by the admin: the server detects the URL
-- style (hikvision | dahua | uniview) by probing the NVR when it is saved or tested.
-- Cameras: always an NVR channel on the NVR's login, always enabled — custom URL, own
-- credentials and enabled go.

ALTER TABLE cctv_nvrs
    DROP COLUMN IF EXISTS rtsp_port,
    DROP COLUMN IF EXISTS http_port,
    DROP COLUMN IF EXISTS channel_count,
    DROP COLUMN IF EXISTS transport,
    DROP COLUMN IF EXISTS enabled,
    DROP COLUMN IF EXISTS path_template;

ALTER TABLE cctv_nvrs DROP CONSTRAINT IF EXISTS cctv_nvrs_vendor_check;
UPDATE cctv_nvrs SET vendor = 'hikvision' WHERE vendor NOT IN ('hikvision', 'dahua', 'uniview');
ALTER TABLE cctv_nvrs ALTER COLUMN vendor SET DEFAULT 'hikvision';
ALTER TABLE cctv_nvrs ADD CONSTRAINT cctv_nvrs_vendor_check CHECK (vendor IN ('hikvision', 'dahua', 'uniview'));

ALTER TABLE cctv_cameras
    DROP COLUMN IF EXISTS rtsp_url_override,
    DROP COLUMN IF EXISTS username,
    DROP COLUMN IF EXISTS password_ciphertext,
    DROP COLUMN IF EXISTS password_nonce,
    DROP COLUMN IF EXISTS enabled;
