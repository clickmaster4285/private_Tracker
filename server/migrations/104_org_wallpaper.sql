-- 104_org_wallpaper.sql
-- One desktop wallpaper for every PC (Settings → Runtime Policies → Desktop wallpaper).
-- Single row (id = 1). sha256 = '' means "no wallpaper". The picture is the content-addressed file
-- WALLPAPER_MEDIA_DIR/<rel_path> (= <sha256>.jpg | <sha256>.png; nothing else can be stored, so a
-- path can never leave that folder).
-- PCs receive {active, sha256, bytes, contentType, style, version} in POST /machines/self/sync and
-- download GET /machines/self/wallpaper/:sha256 (machine token). version +1 on every change.
-- Never paused (Windows administrator at the screen, "Remove restrictions", "Pause lockdown" leave it
-- on); only Remove on the web, uninstall and teardown clear it on a PC.
CREATE TABLE IF NOT EXISTS org_wallpaper (
    id            INTEGER     PRIMARY KEY DEFAULT 1 CHECK (id = 1),
    sha256        TEXT        NOT NULL DEFAULT '' CHECK (sha256 = '' OR sha256 ~ '^[0-9a-f]{64}$'),
    rel_path      TEXT        NOT NULL DEFAULT '' CHECK (rel_path = '' OR rel_path ~ '^[0-9a-f]{64}\.(jpg|png)$'),
    content_type  TEXT        NOT NULL DEFAULT '' CHECK (content_type IN ('', 'image/jpeg', 'image/png')),
    bytes         BIGINT      NOT NULL DEFAULT 0 CHECK (bytes >= 0),
    width         INTEGER     NOT NULL DEFAULT 0,
    height        INTEGER     NOT NULL DEFAULT 0,
    style         TEXT        NOT NULL DEFAULT 'fill'
                  CHECK (style IN ('fill', 'fit', 'stretch', 'center', 'tile', 'span')),
    original_name TEXT        NOT NULL DEFAULT '',
    version       BIGINT      NOT NULL DEFAULT 0,
    updated_at    TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_by    UUID        NULL REFERENCES users(id) ON DELETE SET NULL
);

INSERT INTO org_wallpaper (id) VALUES (1) ON CONFLICT (id) DO NOTHING;
