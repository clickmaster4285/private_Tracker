-- 128: On-screen watermark (officer / seat / time) runtime switch.
--   watermark — show a faint, click-through watermark across every monitor on the PCs (default ON).
-- Org-wide switch (Runtime Policies) + nullable snapshot column on the published policy bundle
-- (NULL = a version published before 128 → omitted, the PC uses its default: watermark on).

ALTER TABLE org_runtime_settings    ADD COLUMN IF NOT EXISTS watermark BOOLEAN NOT NULL DEFAULT TRUE;
ALTER TABLE dlp_policy_client_flags ADD COLUMN IF NOT EXISTS watermark BOOLEAN NULL;
