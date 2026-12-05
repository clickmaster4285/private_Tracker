package models

import "time"

// OrgWallpaper is the single org_wallpaper row (migration 104): one desktop wallpaper for every
// PC, set on the web (Settings → Runtime Policies → Desktop wallpaper). Sha256 = "" means none.
// The picture is the content-addressed file WALLPAPER_MEDIA_DIR/<RelPath> (<sha256>.jpg|.png).
type OrgWallpaper struct {
	Sha256        string
	RelPath       string
	ContentType   string // image/jpeg | image/png ('' when none)
	Bytes         int64
	Width         int
	Height        int
	Style         string // fill | fit | stretch | center | tile | span
	OriginalName  string // file name the admin uploaded (display only, never used as a path)
	Version       int64  // +1 on every change (upload, style, remove)
	UpdatedAt     time.Time
	UpdatedBy     *string // users.id
	UpdatedByName string  // resolved at read time ('' when unknown)
}

// Active reports whether a wallpaper is set.
func (w OrgWallpaper) Active() bool { return w.Sha256 != "" }
