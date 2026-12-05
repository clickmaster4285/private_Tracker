package dto

import "time"

// WallpaperResponse is GET|POST|PATCH|DELETE /api/v1/settings/wallpaper (web, JWT + RBAC
// settings/tracking): the org desktop wallpaper plus how many PCs have applied it.
type WallpaperResponse struct {
	Active        bool      `json:"active"`
	Sha256        string    `json:"sha256"`
	ContentType   string    `json:"contentType"`
	Bytes         int64     `json:"bytes"`
	Width         int       `json:"width"`
	Height        int       `json:"height"`
	Style         string    `json:"style"`
	OriginalName  string    `json:"originalName"`
	Version       int64     `json:"version"`
	UpdatedAt     time.Time `json:"updatedAt"`
	UpdatedBy     *string   `json:"updatedBy,omitempty"`
	UpdatedByName string    `json:"updatedByName"`
	// The database says a wallpaper is set but its file is gone on the API host (upload it again).
	FileMissing bool `json:"fileMissing"`
	// Coverage over active PCs (machines.pc_status.wallpaper reported by each PC's service).
	AppliedPcs      int `json:"appliedPcs"`      // reported this picture as applied
	FailedPcs       int `json:"failedPcs"`       // reported state failed
	NotSupportedPcs int `json:"notSupportedPcs"` // never reported a wallpaper state (tracker < 0.0.20)
	OnlinePcs       int `json:"onlinePcs"`       // seen in the last 90 s
	TotalPcs        int `json:"totalPcs"`        // active PCs
}

// UpdateWallpaperStyleRequest is PATCH /api/v1/settings/wallpaper.
type UpdateWallpaperStyleRequest struct {
	Style string `json:"style"`
}

// WallpaperMachineWire is the "wallpaper" object of the POST /api/v1/machines/self/sync answer
// (machine token). {active:false, version} = no wallpaper (the PC restores each account's own);
// a missing key = no information (the PC keeps what it has). The PC downloads the picture from
// GET /api/v1/machines/self/wallpaper/<sha256> and checks bytes + sha256; it never gets a path.
type WallpaperMachineWire struct {
	Active      bool   `json:"active"`
	Sha256      string `json:"sha256,omitempty"`
	Bytes       int64  `json:"bytes,omitempty"`
	ContentType string `json:"contentType,omitempty"`
	Style       string `json:"style,omitempty"`
	Version     int64  `json:"version"`
}
