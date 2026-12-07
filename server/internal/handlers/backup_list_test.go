package handlers

import (
	"context"
	"net/http"
	"net/http/httptest"
	"os"
	"testing"

	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

// TestBackupListQueries runs GET /backups' SQL against a real database for every filter
// (read-only). Set BACKUP_TEST_DSN to run it.
func TestBackupListQueries(t *testing.T) {
	dsn := os.Getenv("BACKUP_TEST_DSN")
	if dsn == "" {
		t.Skip("BACKUP_TEST_DSN not set")
	}
	pool, err := pgxpool.New(context.Background(), dsn)
	if err != nil {
		t.Fatal(err)
	}
	defer pool.Close()
	h := &BackupHandler{pool: pool}
	e := echo.New()
	for _, q := range []string{"", "status=ok", "status=overdue", "status=failed", "status=running",
		"status=never", "search=a", "search=a&status=overdue", "page=2&perPage=1"} {
		rec := httptest.NewRecorder()
		c := e.NewContext(httptest.NewRequest(http.MethodGet, "/api/v1/backups?"+q, nil), rec)
		if err := h.list(c); err != nil || rec.Code != http.StatusOK {
			t.Errorf("?%s → %d %v %s", q, rec.Code, err, rec.Body.String())
		}
	}
}
