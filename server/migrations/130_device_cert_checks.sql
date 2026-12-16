-- 130: Per-PC certificate enforcement (phase 2 of 125).
--
-- The tracker signs every machine-token request with its certificate key; the server verifies it
-- against the PC's live certificate (DEVICE_CERT_MODE = off | monitor | enforce).

-- The issued certificate itself, so the server can verify signatures with its public key.
ALTER TABLE device_certs ADD COLUMN IF NOT EXISTS cert_pem TEXT NOT NULL DEFAULT '';
-- Last time a request signed with this certificate verified.
ALTER TABLE device_certs ADD COLUMN IF NOT EXISTS last_verified_at TIMESTAMPTZ NULL;

-- Latest check result per PC (ok / no_cert / unsigned / bad_signature / bad_time / replayed),
-- for the rollout report before enforcement is switched on.
ALTER TABLE machines ADD COLUMN IF NOT EXISTS cert_check TEXT NOT NULL DEFAULT '';
ALTER TABLE machines ADD COLUMN IF NOT EXISTS cert_check_at TIMESTAMPTZ NULL;
