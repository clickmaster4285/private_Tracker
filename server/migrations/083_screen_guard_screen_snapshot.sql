-- ScreenGuard alerts also carry a desktop screenshot taken at the moment of the alert (before the
-- lock screen appears), next to the annotated webcam snapshot. Stored under SCREEN_GUARD_MEDIA_DIR
-- as {emp}/{yyyy}/{MM}/{dd}/{id}_screen.jpg.
ALTER TABLE screen_guard_events ADD COLUMN IF NOT EXISTS screen_rel_path TEXT NOT NULL DEFAULT '';
ALTER TABLE screen_guard_events ADD COLUMN IF NOT EXISTS screen_bytes    INT  NOT NULL DEFAULT 0;
