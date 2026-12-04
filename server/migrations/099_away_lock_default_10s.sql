-- 099: "Face presence lock" defaults to 10 s (was 0 = off). New PCs get 10 s; PCs still on 0
-- (never set by an admin, e.g. Face Gate turned on after 095) move to 10 s once.
ALTER TABLE machines ALTER COLUMN away_lock_sec SET DEFAULT 10;
UPDATE machines SET away_lock_sec = 10 WHERE away_lock_sec = 0;
