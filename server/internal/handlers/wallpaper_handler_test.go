package handlers

import (
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"

	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

// machineDownloadCtx builds a context for GET /api/v1/machines/self/wallpaper/:sha.
func machineDownloadCtx(sha string) (echo.Context, *httptest.ResponseRecorder) {
	e := echo.New()
	req := httptest.NewRequest(http.MethodGet, "/api/v1/machines/self/wallpaper/x", nil)
	rec := httptest.NewRecorder()
	c := e.NewContext(req, rec)
	c.SetParamNames("sha")
	c.SetParamValues(sha)
	return c, rec
}

func TestWallpaperMachineDownloadRejectsBadSha(t *testing.T) {
	h := NewWallpaperHandler(nil, nil, 1, 10) // no service needed: refused before any lookup
	for _, sha := range []string{
		"", "abc", strings.Repeat("A", 64), "../" + strings.Repeat("a", 61),
		strings.Repeat("a", 63) + "/", strings.Repeat("a", 64) + ".jpg", strings.Repeat("g", 64),
	} {
		c, rec := machineDownloadCtx(sha)
		if err := h.MachineDownload(c); err != nil {
			t.Fatalf("%q: %v", sha, err)
		}
		if rec.Code != http.StatusBadRequest {
			t.Errorf("%q: status %d, want 400", sha, rec.Code)
		}
	}
}

func TestWallpaperMachineDownloadGateFull(t *testing.T) {
	h := NewWallpaperHandler(nil, nil, 2, 17)
	h.slots <- struct{}{} // two downloads already running
	h.slots <- struct{}{}
	c, rec := machineDownloadCtx(strings.Repeat("ab", 32))
	if err := h.MachineDownload(c); err != nil {
		t.Fatal(err)
	}
	if rec.Code != http.StatusTooManyRequests {
		t.Fatalf("status %d, want 429", rec.Code)
	}
	if got := rec.Header().Get("Retry-After"); got != "17" {
		t.Fatalf("Retry-After = %q, want 17", got)
	}
	if len(h.slots) != 2 {
		t.Fatalf("a refused request changed the gate (%d slots used)", len(h.slots))
	}
}

func TestNewWallpaperHandlerDefaults(t *testing.T) {
	h := NewWallpaperHandler(nil, nil, 0, 0)
	if cap(h.slots) != 25 || h.retryAfter != 10 {
		t.Fatalf("defaults = %d slots / %d s, want 25 / 10", cap(h.slots), h.retryAfter)
	}
}

func TestWallpaperErrStatus(t *testing.T) {
	cases := []struct {
		err  error
		want int
	}{
		{services.ErrWallpaperEmpty, http.StatusBadRequest},
		{services.ErrWallpaperType, http.StatusBadRequest},
		{services.ErrWallpaperCorrupt, http.StatusBadRequest},
		{fmt.Errorf("%w (this one is 10×10)", services.ErrWallpaperDimensions), http.StatusBadRequest},
		{services.ErrWallpaperStyle, http.StatusBadRequest},
		{fmt.Errorf("%w (the limit is 10 MB)", services.ErrWallpaperTooLarge), http.StatusRequestEntityTooLarge},
		{services.ErrNoWallpaper, http.StatusNotFound},
		{errors.New("connection refused"), http.StatusInternalServerError},
	}
	for _, tc := range cases {
		if got := wallpaperErrStatus(tc.err); got != tc.want {
			t.Errorf("%v → %d, want %d", tc.err, got, tc.want)
		}
	}
}

func TestWallpaperAdminRoutesNeedLogin(t *testing.T) {
	h := NewWallpaperHandler(nil, nil, 1, 10)
	e := echo.New()
	for name, fn := range map[string]echo.HandlerFunc{
		"get": h.Get, "upload": h.Upload, "style": h.SetStyle, "remove": h.Remove, "image": h.Image,
	} {
		rec := httptest.NewRecorder()
		c := e.NewContext(httptest.NewRequest(http.MethodGet, "/api/v1/settings/wallpaper", nil), rec)
		if err := fn(c); err != nil {
			t.Fatalf("%s: %v", name, err)
		}
		if rec.Code != http.StatusUnauthorized {
			t.Errorf("%s without user: status %d, want 401", name, rec.Code)
		}
	}
	// A user id but no access checker wired → refused (never open by accident).
	rec := httptest.NewRecorder()
	c := e.NewContext(httptest.NewRequest(http.MethodGet, "/api/v1/settings/wallpaper", nil), rec)
	c.Set("user_id", "3f2504e0-4f89-11d3-9a0c-0305e82c3301")
	if err := h.Get(c); err != nil {
		t.Fatal(err)
	}
	if rec.Code == http.StatusOK {
		t.Fatal("request allowed without an access check")
	}
}
