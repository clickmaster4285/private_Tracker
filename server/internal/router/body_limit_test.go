package router

import (
	"bytes"
	"net/http"
	"net/http/httptest"
	"testing"

	"github.com/labstack/echo/v4"
)

func TestBodyLimitSkipsBackupRepo(t *testing.T) {
	e := echo.New()
	e.Use(BodyLimit())
	ok := func(c echo.Context) error { return c.NoContent(http.StatusOK) }
	e.POST("/api/v1/backup/repo/*", ok)
	e.POST("/api/v1/app-items/sync", ok)
	body := bytes.Repeat([]byte("x"), 25<<20) // 25 MB, like a large restic pack
	for path, want := range map[string]int{
		"/api/v1/backup/repo/data/abc": http.StatusOK,
		"/api/v1/app-items/sync":       http.StatusRequestEntityTooLarge,
	} {
		rec := httptest.NewRecorder()
		e.ServeHTTP(rec, httptest.NewRequest(http.MethodPost, path, bytes.NewReader(body)))
		if rec.Code != want {
			t.Errorf("%s: got %d want %d", path, rec.Code, want)
		}
	}
}
