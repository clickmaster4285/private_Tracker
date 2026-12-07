-- 109_backup_excludes_cache.sql
-- An early copy of 108 shipped the exclude pattern 'Cache', which skips EVERY folder named
-- "Cache" on a PC (user project folders too). Replace it with the browser cache folders it was
-- meant for (Chromium Cache_Data, Firefox cache2). Only touches a list that still holds 'Cache'.
UPDATE org_backup_settings
SET excludes = array_remove(excludes, 'Cache') ||
               ARRAY(SELECT x FROM unnest(ARRAY['Cache_Data', 'cache2']::TEXT[]) AS x WHERE NOT (x = ANY(excludes)))
WHERE 'Cache' = ANY(excludes);
