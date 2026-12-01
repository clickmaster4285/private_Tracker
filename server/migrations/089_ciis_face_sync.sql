-- 089_ciis_face_sync.sql
-- Face profiles can now come from CIIS (separate system, separate database). Alpha pulls each
-- CIIS employee's enrollment photos + InsightFace buffalo_l embeddings over the CIIS API and
-- stores its own copy (photos as enrollment samples, embeddings encrypted like any other).
--
-- source_system  NULL = enrolled in Alpha; 'ciis' = imported from CIIS.
-- source_ref     fingerprint of the CIIS face entries the profile was built from. A different
--                fingerprint on the next sync means CIIS re-enrolled the person → re-import.

ALTER TABLE employee_face_profiles ADD COLUMN IF NOT EXISTS source_system TEXT;
ALTER TABLE employee_face_profiles ADD COLUMN IF NOT EXISTS source_ref    TEXT NOT NULL DEFAULT '';

CREATE INDEX IF NOT EXISTS idx_face_profiles_source
    ON employee_face_profiles (source_system, employee_id)
    WHERE source_system IS NOT NULL;

ALTER TABLE ciis_sync_runs ADD COLUMN IF NOT EXISTS faces_imported INT NOT NULL DEFAULT 0;
ALTER TABLE ciis_sync_runs ADD COLUMN IF NOT EXISTS faces_revoked  INT NOT NULL DEFAULT 0;
ALTER TABLE ciis_sync_runs ADD COLUMN IF NOT EXISTS faces_failed   INT NOT NULL DEFAULT 0;
