package handlers

// One desktop wallpaper for every PC (Settings → Runtime Policies → Desktop wallpaper).
//
//   GET    /api/v1/settings/wallpaper            (JWT + RBAC settings/tracking) current + PC coverage
//   POST   /api/v1/settings/wallpaper            (JWT + RBAC) multipart file (JPG/PNG) + style
//   PATCH  /api/v1/settings/wallpaper            (JWT + RBAC) {style}
//   DELETE /api/v1/settings/wallpaper            (JWT + RBAC) remove from every PC
//   GET    /api/v1/settings/wallpaper/image?v=   (JWT + RBAC) the picture (preview)
//   GET    /api/v1/machines/self/wallpaper/:sha  (machine token) the picture for the PC
//
// The PCs learn about a change from the "wallpaper" object of POST /machines/self/sync
// (MachineHandler.Sync); every change wakes their /machines/self/wait long-poll (NotifyAll).

import (
	"errors"
	"io"
	"log"
	"net/http"
	"os"
	"strconv"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

// WallpaperHandler serves the org desktop wallpaper to the web and to the PCs.
type WallpaperHandler struct {
	svc    *services.WallpaperService
	access *services.AccessChecker
	// PC downloads at once (fleet stampede after an upload); full → 429 + Retry-After.
	slots      chan struct{}
	retryAfter int
}

// NewWallpaperHandler builds the handler. maxConcurrent ≤ 0 → 25, retryAfterSec ≤ 0 → 10.
func NewWallpaperHandler(svc *services.WallpaperService, access *services.AccessChecker, maxConcurrent, retryAfterSec int) *WallpaperHandler {
	if maxConcurrent <= 0 {
		maxConcurrent = 25
	}
	if retryAfterSec <= 0 {
		retryAfterSec = 10
	}
	return &WallpaperHandler{svc: svc, access: access, slots: make(chan struct{}, maxConcurrent), retryAfter: retryAfterSec}
}

// SetWallpaperService adds the "wallpaper" object to the PC sync answer (Sync).
func (h *MachineHandler) SetWallpaperService(s *services.WallpaperService) { h.wallpaper = s }

// authorize answers 401 / 403 / 500 itself and returns false when the caller may not use the
// wallpaper endpoints (system admin, or a role holding settings/tracking).
func (h *WallpaperHandler) authorize(c echo.Context) (bool, error) {
	uid, _ := c.Get("user_id").(string)
	if uid == "" {
		return false, apiErr(c, http.StatusUnauthorized, "Not authenticated")
	}
	if h.access == nil {
		return false, apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	_, isAdmin, has, err := h.access.Check(c.Request().Context(), uid, services.WallpaperPermission)
	if err != nil {
		return false, apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !isAdmin && !has {
		return false, apiErr(c, http.StatusForbidden, "Missing settings/tracking permission")
	}
	return true, nil
}

// wallpaperErrStatus maps a service error to its HTTP status (validation = 400, too large = 413,
// nothing set = 404, anything else = 500).
func wallpaperErrStatus(err error) int {
	switch {
	case errors.Is(err, services.ErrWallpaperTooLarge):
		return http.StatusRequestEntityTooLarge
	case errors.Is(err, services.ErrWallpaperEmpty),
		errors.Is(err, services.ErrWallpaperType),
		errors.Is(err, services.ErrWallpaperCorrupt),
		errors.Is(err, services.ErrWallpaperDimensions),
		errors.Is(err, services.ErrWallpaperStyle):
		return http.StatusBadRequest
	case errors.Is(err, services.ErrNoWallpaper):
		return http.StatusNotFound
	default:
		return http.StatusInternalServerError
	}
}

func (h *WallpaperHandler) svcErr(c echo.Context, err error, what string) error {
	code := wallpaperErrStatus(err)
	if code == http.StatusInternalServerError {
		log.Printf("[wallpaper] %s: %v", what, err)
		return apiErr(c, code, "Could not "+what+" — try again")
	}
	return apiErr(c, code, err.Error())
}

// Get — GET /api/v1/settings/wallpaper.
func (h *WallpaperHandler) Get(c echo.Context) error {
	if ok, err := h.authorize(c); !ok {
		return err
	}
	resp, err := h.svc.Get(c.Request().Context())
	if err != nil {
		return h.svcErr(c, err, "load the wallpaper")
	}
	return c.JSON(http.StatusOK, resp)
}

// Upload — POST /api/v1/settings/wallpaper (multipart: file, optional style). The picture is
// checked from its bytes (never the file name or the browser's Content-Type).
func (h *WallpaperHandler) Upload(c echo.Context) error {
	if ok, err := h.authorize(c); !ok {
		return err
	}
	limit := h.svc.MaxBytes()
	tooLarge := "The picture is larger than " + services.FormatWallpaperBytes(limit) + " — choose a smaller one"
	fh, err := c.FormFile("file")
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "Choose a JPG or PNG picture to upload")
	}
	if fh.Size > limit {
		return apiErr(c, http.StatusRequestEntityTooLarge, tooLarge)
	}
	src, err := fh.Open()
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "The uploaded file could not be read")
	}
	defer src.Close()
	data, err := io.ReadAll(io.LimitReader(src, limit+1))
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "The uploaded file could not be read")
	}
	if int64(len(data)) > limit {
		return apiErr(c, http.StatusRequestEntityTooLarge, tooLarge)
	}
	uid, _ := c.Get("user_id").(string)
	resp, err := h.svc.Upload(c.Request().Context(), uid, data, fh.Filename, c.FormValue("style"))
	if err != nil {
		return h.svcErr(c, err, "save the wallpaper")
	}
	return c.JSON(http.StatusOK, resp)
}

// SetStyle — PATCH /api/v1/settings/wallpaper {style}.
func (h *WallpaperHandler) SetStyle(c echo.Context) error {
	if ok, err := h.authorize(c); !ok {
		return err
	}
	var req dto.UpdateWallpaperStyleRequest
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if strings.TrimSpace(req.Style) == "" {
		return apiErr(c, http.StatusBadRequest, services.ErrWallpaperStyle.Error())
	}
	uid, _ := c.Get("user_id").(string)
	resp, err := h.svc.SetStyle(c.Request().Context(), uid, req.Style)
	if err != nil {
		return h.svcErr(c, err, "change the style")
	}
	return c.JSON(http.StatusOK, resp)
}

// Remove — DELETE /api/v1/settings/wallpaper: every PC restores each account's own wallpaper.
func (h *WallpaperHandler) Remove(c echo.Context) error {
	if ok, err := h.authorize(c); !ok {
		return err
	}
	uid, _ := c.Get("user_id").(string)
	resp, err := h.svc.Remove(c.Request().Context(), uid)
	if err != nil {
		return h.svcErr(c, err, "remove the wallpaper")
	}
	return c.JSON(http.StatusOK, resp)
}

// Image — GET /api/v1/settings/wallpaper/image?v=<sha> (v only busts the browser cache).
func (h *WallpaperHandler) Image(c echo.Context) error {
	if ok, err := h.authorize(c); !ok {
		return err
	}
	abs, ct, sha, mod, ok, err := h.svc.CurrentFile(c.Request().Context())
	if err != nil {
		return h.svcErr(c, err, "load the picture")
	}
	if !ok {
		return apiErr(c, http.StatusNotFound, "No wallpaper picture on the server")
	}
	return serveWallpaperFile(c, abs, ct, sha, mod)
}

// MachineDownload — GET /api/v1/machines/self/wallpaper/:sha (machine token). Serves only the
// CURRENT picture: any other id → 404. The PC checks size + SHA-256 and builds its own file path.
func (h *WallpaperHandler) MachineDownload(c echo.Context) error {
	sha := c.Param("sha")
	if !services.IsWallpaperSha(sha) {
		return apiErr(c, http.StatusBadRequest, "Invalid picture id")
	}
	// Admission first, so a fleet stampede after an upload costs no database reads once full.
	select {
	case h.slots <- struct{}{}:
		defer func() { <-h.slots }()
	default:
		c.Response().Header().Set("Retry-After", strconv.Itoa(h.retryAfter))
		return apiErr(c, http.StatusTooManyRequests, "Wallpaper download capacity full; retry after Retry-After seconds")
	}
	abs, ct, cur, mod, ok, err := h.svc.CurrentFile(c.Request().Context())
	if err != nil {
		log.Printf("[wallpaper] machine download: %v", err)
		return apiErr(c, http.StatusInternalServerError, "Could not load the wallpaper")
	}
	if !ok || cur != sha {
		return apiErr(c, http.StatusNotFound, "Not the current wallpaper")
	}
	return serveWallpaperFile(c, abs, ct, cur, mod)
}

// serveWallpaperFile streams the picture. Content-Type and ETag are set first, so
// http.ServeContent answers If-None-Match with 304 and Range with 206.
func serveWallpaperFile(c echo.Context, abs, contentType, sha string, mod time.Time) error {
	f, err := os.Open(abs)
	if err != nil {
		return apiErr(c, http.StatusNotFound, "The wallpaper file is missing on the server")
	}
	defer f.Close()
	hd := c.Response().Header()
	hd.Set(echo.HeaderContentType, contentType)
	hd.Set("ETag", `"`+sha+`"`)
	hd.Set("Cache-Control", "private, no-cache")
	hd.Set("X-Content-Type-Options", "nosniff")
	http.ServeContent(c.Response(), c.Request(), "", mod, f)
	return nil
}
