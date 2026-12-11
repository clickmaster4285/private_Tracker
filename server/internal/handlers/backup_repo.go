package handlers

// restic REST backend (protocol v1 + v2) served by the API itself — no separate rest-server.
// Each PC gets ONE repository: BACKUP_DIR/<machine uuid>/. Auth is HTTP Basic
// user = machine uuid, password = machine token (restic only speaks Basic auth in the URL), so a
// PC can only ever reach its own repository.
//
// Append-only: a PC can create the repository and add files, but never delete or overwrite one
// (DELETE only for locks/, which restic removes after every run). Old snapshots are removed by
// the server's own daily prune (backup_handler.go), never by the PC — a compromised or wiped PC
// cannot destroy its backups.
//
// Layout (same as restic's local backend, so the server's own restic binary reads it directly):
//   config, keys/<id>, locks/<id>, snapshots/<id>, index/<id>, data/<id[0:2]>/<id>

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"io/fs"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/labstack/echo/v4"
)

const (
	resticV2MediaType = "application/vnd.x.restic.rest.v2"
	resticMaxObject   = 2 << 30 // 2 GiB — restic packs are ~16-128 MiB
	resticActiveWin   = 3 * time.Minute
)

var (
	resticTypes  = map[string]bool{"data": true, "keys": true, "locks": true, "snapshots": true, "index": true}
	resticNameRe = regexp.MustCompile(`^[0-9a-f]{64}$`)
)

// backupAdmission limits how many PCs upload at the same time (Scale/Admission Rule). A PC
// counts as active while it made a request in the last 3 minutes.
type backupAdmission struct {
	mu     sync.Mutex
	max    int
	active map[string]time.Time
}

func (a *backupAdmission) admit(mid string) bool {
	if a.max <= 0 {
		return true
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	now := time.Now()
	for k, t := range a.active {
		if now.Sub(t) > resticActiveWin {
			delete(a.active, k)
		}
	}
	if _, ok := a.active[mid]; ok || len(a.active) < a.max {
		a.active[mid] = now
		return true
	}
	return false
}

// repoAuth checks the Basic password (= machine token; the user name is ignored — the PC only
// knows its token) and returns the machine uuid and its repository directory.
func (h *BackupHandler) repoAuth(c echo.Context) (string, string, error) {
	_, pass, ok := c.Request().BasicAuth()
	if !ok || pass == "" {
		c.Response().Header().Set("WWW-Authenticate", `Basic realm="backup"`)
		return "", "", echo.NewHTTPError(http.StatusUnauthorized, "missing credentials")
	}
	var id, status string
	err := h.pool.QueryRow(c.Request().Context(),
		`SELECT id::text, status FROM machines WHERE token_hash = $1 AND token_hash <> ''`, hashToken(pass)).Scan(&id, &status)
	if errors.Is(err, pgx.ErrNoRows) {
		return "", "", echo.NewHTTPError(http.StatusUnauthorized, "unknown machine")
	}
	if err != nil {
		return "", "", echo.NewHTTPError(http.StatusInternalServerError, "auth failed")
	}
	if status != "active" {
		return "", "", echo.NewHTTPError(http.StatusForbidden, "PC disabled")
	}
	return id, h.repoDir(id), nil
}

// Repo serves every restic REST call under /api/v1/backup/repo/*.
func (h *BackupHandler) Repo(c echo.Context) error {
	mid, root, err := h.repoAuth(c)
	if err != nil {
		return err
	}
	if !h.admission.admit(mid) {
		c.Response().Header().Set("Retry-After", strconv.Itoa(h.retryAfterSec))
		return c.String(http.StatusServiceUnavailable, "too many PCs backing up — retry later")
	}
	return h.serveRepo(c, mid, root)
}

// Import serves /api/v1/backup/import/:grant/* — READ-ONLY access to ANOTHER PC's repository for
// one restore (web "Restore to another PC", e.g. after Windows was reinstalled and the PC came back
// as a new machine). Basic password = the target PC's own machine token; :grant = the random token
// from backup_import_grants, which must name this PC as target and not be expired. Only GET / HEAD:
// the PC runs restic with --no-lock, so nothing is ever written into the source repository.
func (h *BackupHandler) Import(c echo.Context) error {
	target, _, err := h.repoAuth(c)
	if err != nil {
		return err
	}
	m := c.Request().Method
	if m != http.MethodGet && m != http.MethodHead {
		return c.NoContent(http.StatusForbidden)
	}
	var source string
	err = h.pool.QueryRow(c.Request().Context(), `SELECT source_machine::text FROM backup_import_grants
		WHERE token_hash = $1 AND target_machine::text = $2 AND expires_at > NOW()`,
		hashToken(c.Param("grant")), target).Scan(&source)
	if errors.Is(err, pgx.ErrNoRows) {
		return c.String(http.StatusForbidden, "restore grant unknown or expired — start the restore again from the web")
	}
	if err != nil {
		return c.NoContent(http.StatusInternalServerError)
	}
	return h.serveRepo(c, source, h.repoDir(source))
}

// serveRepo answers one restic REST call against an already-authorised repository root.
func (h *BackupHandler) serveRepo(c echo.Context, mid, root string) error {
	rest := strings.Trim(c.Param("*"), "/")
	req := c.Request()
	parts := []string{}
	if rest != "" {
		parts = strings.Split(rest, "/")
	}

	switch {
	case len(parts) == 0:
		if req.Method == http.MethodPost && req.URL.Query().Get("create") == "true" {
			return h.repoCreate(c, root)
		}
		return c.NoContent(http.StatusMethodNotAllowed)

	case len(parts) == 1 && parts[0] == "config":
		return h.repoFile(c, mid, filepath.Join(root, "config"), "config", "")

	case len(parts) == 1 && resticTypes[parts[0]]:
		if req.Method != http.MethodGet {
			return c.NoContent(http.StatusMethodNotAllowed)
		}
		return h.repoList(c, root, parts[0])

	case len(parts) == 2 && resticTypes[parts[0]] && resticNameRe.MatchString(parts[1]):
		p := filepath.Join(root, parts[0], parts[1])
		if parts[0] == "data" {
			p = filepath.Join(root, "data", parts[1][:2], parts[1])
		}
		return h.repoFile(c, mid, p, parts[0], parts[1])
	}
	return c.NoContent(http.StatusNotFound)
}

func (h *BackupHandler) repoCreate(c echo.Context, root string) error {
	for t := range resticTypes {
		if err := os.MkdirAll(filepath.Join(root, t), 0o700); err != nil {
			return c.String(http.StatusInternalServerError, "create failed")
		}
	}
	for i := 0; i < 256; i++ {
		if err := os.MkdirAll(filepath.Join(root, "data", hex.EncodeToString([]byte{byte(i)})), 0o700); err != nil {
			return c.String(http.StatusInternalServerError, "create failed")
		}
	}
	return c.NoContent(http.StatusOK)
}

func (h *BackupHandler) repoList(c echo.Context, root, typ string) error {
	type entry struct {
		Name string `json:"name"`
		Size int64  `json:"size"`
	}
	entries := []entry{}
	dir := filepath.Join(root, typ)
	walk := func(d string) error {
		items, err := os.ReadDir(d)
		if err != nil {
			if errors.Is(err, fs.ErrNotExist) {
				return nil
			}
			return err
		}
		for _, it := range items {
			if it.IsDir() || !resticNameRe.MatchString(it.Name()) {
				continue
			}
			info, err := it.Info()
			if err != nil {
				continue
			}
			entries = append(entries, entry{it.Name(), info.Size()})
		}
		return nil
	}
	if typ == "data" {
		subs, err := os.ReadDir(dir)
		if err != nil && !errors.Is(err, fs.ErrNotExist) {
			return c.String(http.StatusInternalServerError, "list failed")
		}
		for _, s := range subs {
			if s.IsDir() {
				if err := walk(filepath.Join(dir, s.Name())); err != nil {
					return c.String(http.StatusInternalServerError, "list failed")
				}
			}
		}
	} else if err := walk(dir); err != nil {
		return c.String(http.StatusInternalServerError, "list failed")
	}

	if strings.Contains(c.Request().Header.Get("Accept"), resticV2MediaType) {
		c.Response().Header().Set(echo.HeaderContentType, resticV2MediaType)
		return json.NewEncoder(c.Response()).Encode(entries)
	}
	names := make([]string, 0, len(entries))
	for _, e := range entries {
		names = append(names, e.Name)
	}
	return c.JSON(http.StatusOK, names)
}

func (h *BackupHandler) repoFile(c echo.Context, mid, path, typ, name string) error {
	req := c.Request()
	switch req.Method {
	case http.MethodHead, http.MethodGet:
		f, err := os.Open(path)
		if err != nil {
			return c.NoContent(http.StatusNotFound)
		}
		defer f.Close()
		info, err := f.Stat()
		if err != nil {
			return c.NoContent(http.StatusInternalServerError)
		}
		c.Response().Header().Set(echo.HeaderContentType, "application/octet-stream")
		http.ServeContent(c.Response(), req, "", info.ModTime(), f) // Range + HEAD handled
		return nil

	case http.MethodPost:
		if req.ContentLength > resticMaxObject {
			return c.NoContent(http.StatusRequestEntityTooLarge)
		}
		if _, err := os.Stat(path); err == nil {
			return c.NoContent(http.StatusForbidden) // append-only: never overwrite
		}
		if err := os.MkdirAll(filepath.Dir(path), 0o700); err != nil {
			return c.NoContent(http.StatusInternalServerError)
		}
		tmp, err := os.CreateTemp(filepath.Dir(path), ".upload-*")
		if err != nil {
			return c.NoContent(http.StatusInternalServerError)
		}
		tmpName := tmp.Name()
		defer os.Remove(tmpName) // no-op once renamed
		hash := sha256.New()
		n, err := io.Copy(io.MultiWriter(tmp, hash), io.LimitReader(req.Body, resticMaxObject+1))
		cerr := tmp.Close()
		if err != nil || cerr != nil {
			return c.NoContent(http.StatusBadRequest)
		}
		if n > resticMaxObject {
			return c.NoContent(http.StatusRequestEntityTooLarge)
		}
		// Every file except config is named by the SHA-256 of its content.
		if typ != "config" && hex.EncodeToString(hash.Sum(nil)) != name {
			return c.String(http.StatusBadRequest, "content hash does not match the file name")
		}
		if err := os.Rename(tmpName, path); err != nil {
			return c.NoContent(http.StatusInternalServerError)
		}
		if typ == "config" && h.pool != nil {
			_, _ = h.pool.Exec(req.Context(), `UPDATE machine_backups SET repo_ready = TRUE, updated_at = NOW()
				WHERE machine_uuid = $1`, mid)
		}
		return c.NoContent(http.StatusOK)

	case http.MethodDelete:
		if typ != "locks" {
			return c.NoContent(http.StatusForbidden) // append-only for the PC
		}
		if err := os.Remove(path); err != nil && !errors.Is(err, fs.ErrNotExist) {
			return c.NoContent(http.StatusInternalServerError)
		}
		return c.NoContent(http.StatusOK)
	}
	return c.NoContent(http.StatusMethodNotAllowed)
}

// dirSize returns the bytes used under a directory (repository size on the server).
func dirSize(root string) int64 {
	var total int64
	_ = filepath.WalkDir(root, func(_ string, d fs.DirEntry, err error) error {
		if err == nil && !d.IsDir() {
			if info, e := d.Info(); e == nil {
				total += info.Size()
			}
		}
		return nil
	})
	return total
}
