package handlers

// PC Backup (migration 108). Every X days each PC's DlpService runs restic through VSS over all
// fixed partitions and uploads only new chunks into its own repository on this server
// (backup_repo.go). The web (/backups, RBAC "backups") sets the schedule, lists each PC's
// snapshots, browses / downloads files straight from the repository with the server's own restic
// binary, and can queue "Backup now" / "Restore to PC" machine commands.
//
// Machine token:  GET  /machines/self/backup/config   POST /machines/self/backup/report
// JWT (backups):  GET|PUT /backups/settings, GET /backups, GET /backups/:id/snapshots,
//                 GET /backups/:id/snapshots/:snap/ls, GET …/download,
//                 POST /backups/:id/backup-now, POST /backups/:id/restore

import (
	"bufio"
	"context"
	"crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"math"
	"net/http"
	"os"
	"os/exec"
	"path"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/facecrypto"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

const backupPermission = "backups"

var snapshotIDRe = regexp.MustCompile(`^[0-9a-f]{8,64}$`)

// BackupHandler serves the PC Backup endpoints and the restic REST backend.
type BackupHandler struct {
	pool          *pgxpool.Pool
	dir           string
	restic        string
	key           []byte
	retryAfterSec int
	pruneHourUTC  int
	admission     *backupAdmission
	machines      *MachineHandler
	access        *services.AccessChecker
}

// BackupOptions configures NewBackupHandler.
type BackupOptions struct {
	Dir           string
	ResticPath    string
	CredentialKey string
	MaxConcurrent int
	RetryAfterSec int
	PruneHourUTC  int
}

func NewBackupHandler(pool *pgxpool.Pool, machines *MachineHandler, access *services.AccessChecker, o BackupOptions) (*BackupHandler, error) {
	key, err := facecrypto.KeyFromSecret(o.CredentialKey)
	if err != nil {
		return nil, fmt.Errorf("backup credential key: %w", err)
	}
	dir, err := filepath.Abs(o.Dir)
	if err != nil {
		return nil, err
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return nil, fmt.Errorf("backup dir %s: %w", dir, err)
	}
	if o.RetryAfterSec <= 0 {
		o.RetryAfterSec = 300
	}
	o.ResticPath = resolveRestic(o.ResticPath)
	return &BackupHandler{
		pool: pool, dir: dir, restic: o.ResticPath, key: key,
		retryAfterSec: o.RetryAfterSec, pruneHourUTC: o.PruneHourUTC,
		admission: &backupAdmission{max: o.MaxConcurrent, active: map[string]time.Time{}},
		machines:  machines, access: access,
	}, nil
}

// resolveRestic finds the server's restic (browse, download, nightly prune). Without it the PCs
// still back up, but the web cannot open a backup and old snapshots are never pruned — so an
// unset RESTIC_PATH that is not on PATH falls back to a copy next to the server, then to the one
// the Windows installer ships (client/publish/windows/Service/tools).
func resolveRestic(configured string) string {
	configured = strings.TrimSpace(configured)
	if configured != "" && configured != "restic" {
		if _, err := exec.LookPath(configured); err != nil {
			log.Printf("[backup] WARNING: RESTIC_PATH %q not usable (%v) — opening / downloading backups will fail", configured, err)
		}
		return configured
	}
	if p, err := exec.LookPath("restic"); err == nil {
		return p
	}
	exe := "restic"
	if os.PathSeparator == '\\' {
		exe = "restic.exe"
	}
	candidates := []string{
		filepath.Join("tools", exe),
		filepath.Join("bin", exe),
		filepath.Join("..", "client", "publish", "windows", "Service", "tools", exe),
	}
	if self, err := os.Executable(); err == nil {
		dir := filepath.Dir(self)
		candidates = append(candidates, filepath.Join(dir, exe), filepath.Join(dir, "tools", exe))
	}
	for _, c := range candidates {
		if st, err := os.Stat(c); err == nil && !st.IsDir() {
			if abs, err := filepath.Abs(c); err == nil {
				log.Printf("[backup] using restic at %s", abs)
				return abs
			}
		}
	}
	log.Println("[backup] WARNING: restic not found (set RESTIC_PATH) — opening / downloading backups and the nightly prune will fail")
	return "restic"
}

func (h *BackupHandler) repoDir(mid string) string { return filepath.Join(h.dir, mid) }

// ─── Settings ───────────────────────────────────────────────────────────────

type backupSettings struct {
	Enabled      bool      `json:"enabled"`
	IntervalDays int       `json:"intervalDays"`
	KeepLast     int       `json:"keepLast"`
	UploadKbps   int       `json:"uploadKbps"`
	Excludes     []string  `json:"excludes"`
	UpdatedAt    time.Time `json:"updatedAt"`
}

func (h *BackupHandler) loadSettings(ctx context.Context) (backupSettings, error) {
	var s backupSettings
	err := h.pool.QueryRow(ctx, `SELECT enabled, interval_days, keep_last, upload_kbps, excludes, updated_at
		FROM org_backup_settings WHERE id = 1`).
		Scan(&s.Enabled, &s.IntervalDays, &s.KeepLast, &s.UploadKbps, &s.Excludes, &s.UpdatedAt)
	if errors.Is(err, pgx.ErrNoRows) {
		if _, e := h.pool.Exec(ctx, `INSERT INTO org_backup_settings (id) VALUES (1) ON CONFLICT DO NOTHING`); e != nil {
			return s, e
		}
		return h.loadSettings(ctx)
	}
	if s.Excludes == nil {
		s.Excludes = []string{}
	}
	return s, err
}

// allowed checks the caller holds the "backups" permission (or is the company admin).
func (h *BackupHandler) allowed(c echo.Context) error {
	userID, _ := c.Get("user_id").(string)
	if h.access == nil {
		return apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	_, _, ok, err := h.access.Check(c.Request().Context(), userID, backupPermission)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !ok {
		return apiErr(c, http.StatusForbidden, "You do not have access to PC Backups")
	}
	return nil
}

// GetSettings handles GET /api/v1/backups/settings.
func (h *BackupHandler) GetSettings(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	s, err := h.loadSettings(c.Request().Context())
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load backup settings")
	}
	return c.JSON(http.StatusOK, s)
}

// PutSettings handles PUT /api/v1/backups/settings (partial). Every change wakes all PCs.
func (h *BackupHandler) PutSettings(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	var req struct {
		Enabled      *bool     `json:"enabled"`
		IntervalDays *int      `json:"intervalDays"`
		KeepLast     *int      `json:"keepLast"`
		UploadKbps   *int      `json:"uploadKbps"`
		Excludes     *[]string `json:"excludes"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	cur, err := h.loadSettings(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load backup settings")
	}
	if req.Enabled != nil {
		cur.Enabled = *req.Enabled
	}
	if req.IntervalDays != nil {
		if *req.IntervalDays < 1 || *req.IntervalDays > 365 {
			return apiErr(c, http.StatusBadRequest, "Backup interval must be 1 to 365 days")
		}
		cur.IntervalDays = *req.IntervalDays
	}
	if req.KeepLast != nil {
		if *req.KeepLast < 1 || *req.KeepLast > 1000 {
			return apiErr(c, http.StatusBadRequest, "Keep last must be 1 to 1000 backups")
		}
		cur.KeepLast = *req.KeepLast
	}
	if req.UploadKbps != nil {
		if *req.UploadKbps < 0 {
			return apiErr(c, http.StatusBadRequest, "Upload limit cannot be negative")
		}
		cur.UploadKbps = *req.UploadKbps
	}
	if req.Excludes != nil {
		clean := []string{}
		seen := map[string]bool{}
		for _, e := range *req.Excludes {
			e = strings.TrimSpace(e)
			if e == "" || len(e) > 500 || strings.ContainsAny(e, "\r\n") || seen[strings.ToLower(e)] {
				continue
			}
			seen[strings.ToLower(e)] = true
			clean = append(clean, e)
		}
		if len(clean) > 500 {
			return apiErr(c, http.StatusBadRequest, "Too many exclude patterns (max 500)")
		}
		cur.Excludes = clean
	}
	userID, _ := c.Get("user_id").(string)
	var by *string
	if userID != "" {
		by = &userID
	}
	if _, err := h.pool.Exec(ctx, `UPDATE org_backup_settings SET enabled=$1, interval_days=$2, keep_last=$3,
		upload_kbps=$4, excludes=$5, updated_at=NOW(), updated_by=$6::uuid WHERE id = 1`,
		cur.Enabled, cur.IntervalDays, cur.KeepLast, cur.UploadKbps, cur.Excludes, by); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save backup settings")
	}
	if h.machines != nil {
		h.machines.NotifyAll()
	}
	s, _ := h.loadSettings(ctx)
	return c.JSON(http.StatusOK, s)
}

// ─── Machine token ──────────────────────────────────────────────────────────

// repoPassword returns (and on first use creates + seals) the PC's repository password.
func (h *BackupHandler) repoPassword(ctx context.Context, mid string) (string, bool, error) {
	var cipher, nonce []byte
	var ready bool
	err := h.pool.QueryRow(ctx, `SELECT repo_password, repo_nonce, repo_ready FROM machine_backups WHERE machine_uuid = $1`, mid).
		Scan(&cipher, &nonce, &ready)
	if errors.Is(err, pgx.ErrNoRows) {
		raw := make([]byte, 32)
		if _, err := rand.Read(raw); err != nil {
			return "", false, err
		}
		pw := base64.RawURLEncoding.EncodeToString(raw)
		ct, nc, err := facecrypto.Encrypt(h.key, []byte(pw))
		if err != nil {
			return "", false, err
		}
		if _, err := h.pool.Exec(ctx, `INSERT INTO machine_backups (machine_uuid, repo_password, repo_nonce)
			VALUES ($1, $2, $3) ON CONFLICT (machine_uuid) DO NOTHING`, mid, ct, nc); err != nil {
			return "", false, err
		}
		return h.repoPassword(ctx, mid) // re-read: a parallel call may have won the insert
	}
	if err != nil {
		return "", false, err
	}
	plain, err := facecrypto.Decrypt(h.key, cipher, nonce)
	if err != nil {
		return "", false, fmt.Errorf("cannot decrypt the repository password (BACKUP_CREDENTIAL_KEY changed?): %w", err)
	}
	return string(plain), ready, nil
}

// MachineConfig handles GET /api/v1/machines/self/backup/config.
func (h *BackupHandler) MachineConfig(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	s, err := h.loadSettings(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load backup settings")
	}
	resp := map[string]any{
		"enabled":      s.Enabled,
		"intervalDays": s.IntervalDays,
		"uploadKbps":   s.UploadKbps,
		"excludes":     s.Excludes,
		"repoPath":     "/api/v1/backup/repo/",
	}
	// The password is handed out even with backup off: a restore command still needs it.
	pw, ready, err := h.repoPassword(ctx, mid)
	if err != nil {
		log.Printf("[backup] repo password for %s: %v", mid, err)
		return apiErr(c, http.StatusInternalServerError, "Backup repository password unavailable")
	}
	resp["repoPassword"] = pw
	resp["repoReady"] = ready
	var last *time.Time
	var drives []string // nil = an admin has not chosen drives yet → no backup
	_ = h.pool.QueryRow(ctx, `SELECT last_backup_at, drives_selected FROM machine_backups WHERE machine_uuid=$1`, mid).
		Scan(&last, &drives)
	resp["lastBackupAt"] = last
	resp["drives"] = drives
	return c.JSON(http.StatusOK, resp)
}

// backupDrive is one internal drive as the PC reports it.
type backupDrive struct {
	Root       string `json:"root"` // "C:\"
	Label      string `json:"label"`
	FileSystem string `json:"fileSystem"`
	TotalBytes int64  `json:"totalBytes"`
	FreeBytes  int64  `json:"freeBytes"`
	System     bool   `json:"system"` // the drive Windows runs from
}

var driveRootRe = regexp.MustCompile(`^[A-Z]:\\$`)

// normalizeDriveRoot turns "c", "C:", "c:\" into "C:\"; "" when it is not a drive letter.
func normalizeDriveRoot(s string) string {
	s = strings.ToUpper(strings.TrimSpace(s))
	s = strings.TrimRight(s, `\/`)
	if !strings.HasSuffix(s, ":") {
		s += ":"
	}
	s += `\`
	if !driveRootRe.MatchString(s) {
		return ""
	}
	return s
}

// MachineDrives handles POST /api/v1/machines/self/backup/drives — the PC's internal drives.
func (h *BackupHandler) MachineDrives(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	var req struct {
		Drives []backupDrive `json:"drives"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	clean := []backupDrive{}
	seen := map[string]bool{}
	for _, d := range req.Drives {
		d.Root = normalizeDriveRoot(d.Root)
		if d.Root == "" || seen[d.Root] || len(clean) >= 26 {
			continue
		}
		seen[d.Root] = true
		d.Label = clip(d.Label, 64)
		d.FileSystem = clip(d.FileSystem, 16)
		clean = append(clean, d)
	}
	raw, _ := json.Marshal(clean)
	if _, _, err := h.repoPassword(ctx, mid); err != nil { // make sure the row exists
		return apiErr(c, http.StatusInternalServerError, "Backup row unavailable")
	}
	if _, err := h.pool.Exec(ctx, `UPDATE machine_backups SET drives_available=$2, drives_reported_at=NOW()
		WHERE machine_uuid=$1`, mid, raw); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save the drives")
	}
	return c.JSON(http.StatusOK, map[string]bool{"ok": true})
}

// SetDrives handles PUT /api/v1/backups/:id/drives {drives:["C:\\","D:\\"]} — which drives this
// PC backs up. Only drives the PC reported can be chosen; [] = back up nothing.
func (h *BackupHandler) SetDrives(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	mid := c.Param("id")
	var req struct {
		Drives []string `json:"drives"`
	}
	if err := c.Bind(&req); err != nil || req.Drives == nil {
		return apiErr(c, http.StatusBadRequest, `Send {"drives": [...]}`)
	}
	var raw []byte
	err := h.pool.QueryRow(ctx, `SELECT drives_available FROM machine_backups WHERE machine_uuid::text=$1`, mid).Scan(&raw)
	if errors.Is(err, pgx.ErrNoRows) {
		return apiErr(c, http.StatusConflict, "This PC has not reported its drives yet — it does within 15 minutes of being online")
	}
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to read the PC's drives")
	}
	var avail []backupDrive
	_ = json.Unmarshal(raw, &avail)
	known := map[string]bool{}
	for _, d := range avail {
		known[d.Root] = true
	}
	chosen := []string{}
	seen := map[string]bool{}
	for _, d := range req.Drives {
		r := normalizeDriveRoot(d)
		if r == "" || !known[r] {
			return apiErr(c, http.StatusBadRequest, fmt.Sprintf("Drive %q is not on this PC", d))
		}
		if !seen[r] {
			seen[r] = true
			chosen = append(chosen, r)
		}
	}
	if _, err := h.pool.Exec(ctx, `UPDATE machine_backups SET drives_selected=$2, updated_at=NOW() WHERE machine_uuid::text=$1`,
		mid, chosen); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save the drives")
	}
	h.machines.notify(mid)
	return c.JSON(http.StatusOK, map[string]any{"drives": chosen})
}

// MachineReport handles POST /api/v1/machines/self/backup/report.
func (h *BackupHandler) MachineReport(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	var r struct {
		Status       string    `json:"status"` // running | ok | partial | failed
		SnapshotID   string    `json:"snapshotId"`
		StartedAt    time.Time `json:"startedAt"`
		EndedAt      time.Time `json:"endedAt"`
		FilesNew     int64     `json:"filesNew"`
		FilesChanged int64     `json:"filesChanged"`
		FilesTotal   int64     `json:"filesTotal"`
		BytesAdded   int64     `json:"bytesAdded"`
		BytesTotal   int64     `json:"bytesTotal"`
		Errors       int       `json:"errors"`
		Drives       string    `json:"drives"`
		Error        string    `json:"error"`
	}
	if err := c.Bind(&r); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if _, _, err := h.repoPassword(ctx, mid); err != nil { // make sure the row exists
		return apiErr(c, http.StatusInternalServerError, "Backup row unavailable")
	}
	switch r.Status {
	case "running":
		_, _ = h.pool.Exec(ctx, `UPDATE machine_backups SET last_status='running', last_attempt_at=NOW(),
			last_error='', updated_at=NOW() WHERE machine_uuid=$1`, mid)
	case "ok", "partial", "failed":
		if r.StartedAt.IsZero() {
			r.StartedAt = time.Now()
		}
		if r.EndedAt.IsZero() {
			r.EndedAt = time.Now()
		}
		if r.Status != "failed" && !snapshotIDRe.MatchString(r.SnapshotID) {
			return apiErr(c, http.StatusBadRequest, "snapshotId required")
		}
		if _, err := h.pool.Exec(ctx, `INSERT INTO backup_snapshots (machine_uuid, snapshot_id, status, started_at,
			ended_at, files_new, files_changed, files_total, bytes_added, bytes_total, errors, drives, error)
			VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13)`,
			mid, clip(r.SnapshotID, 64), r.Status, r.StartedAt, r.EndedAt, r.FilesNew, r.FilesChanged,
			r.FilesTotal, r.BytesAdded, r.BytesTotal, r.Errors, clip(r.Drives, 200), clip(r.Error, 2000)); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to record the backup")
		}
		if r.Status == "failed" {
			_, _ = h.pool.Exec(ctx, `UPDATE machine_backups SET last_status='failed', last_attempt_at=$2,
				last_error=$3, updated_at=NOW() WHERE machine_uuid=$1`, mid, r.EndedAt, clip(r.Error, 2000))
		} else {
			_, _ = h.pool.Exec(ctx, `UPDATE machine_backups SET last_status=$2, last_attempt_at=$3, last_backup_at=$3,
				last_error=$4, last_snapshot_id=$5, total_bytes=$6, repo_ready=TRUE, updated_at=NOW()
				WHERE machine_uuid=$1`, mid, r.Status, r.EndedAt, clip(r.Error, 2000), r.SnapshotID, r.BytesTotal)
			go h.refreshRepoSize(mid)
		}
		h.machines.events.broadcast(mid)
	default:
		return apiErr(c, http.StatusBadRequest, "Unknown status")
	}
	return c.JSON(http.StatusOK, map[string]bool{"ok": true})
}

func (h *BackupHandler) refreshRepoSize(mid string) {
	size := dirSize(h.repoDir(mid))
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	_, _ = h.pool.Exec(ctx, `UPDATE machine_backups SET repo_bytes=$2 WHERE machine_uuid=$1`, mid, size)
}

// ─── Admin: list ────────────────────────────────────────────────────────────

type backupMachineView struct {
	ID             string     `json:"id"`
	Hostname       string     `json:"hostname"`
	Online         bool       `json:"online"`
	ClientVersion  string     `json:"clientVersion"`
	Employees      []string   `json:"employees"`
	LastStatus     string     `json:"lastStatus"`
	LastBackupAt   *time.Time `json:"lastBackupAt"`
	LastAttemptAt  *time.Time `json:"lastAttemptAt"`
	LastError      string     `json:"lastError"`
	LastSnapshotID string     `json:"lastSnapshotId"`
	TotalBytes     int64      `json:"totalBytes"`
	RepoBytes      int64      `json:"repoBytes"`
	SnapshotCount  int        `json:"snapshotCount"`
	Overdue        bool       `json:"overdue"`
	PendingCommand string     `json:"pendingCommand"`
	// Drives the PC reported, and the ones chosen for backup (null = not chosen yet → no backup).
	DrivesAvailable  json.RawMessage `json:"drivesAvailable"`
	DrivesSelected   []string        `json:"drivesSelected"`
	DrivesReportedAt *time.Time      `json:"drivesReportedAt"`
}

// List handles GET /api/v1/backups?search=&status=&page=&perPage= (status: ok|failed|never|overdue|running).
func (h *BackupHandler) List(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	return h.list(c)
}

func (h *BackupHandler) list(c echo.Context) error {
	ctx := c.Request().Context()
	s, _ := h.loadSettings(ctx)
	page, _ := strconv.Atoi(c.QueryParam("page"))
	perPage, _ := strconv.Atoi(c.QueryParam("perPage"))
	if page < 1 {
		page = 1
	}
	if perPage < 1 || perPage > 100 {
		perPage = 30
	}
	search := strings.TrimSpace(c.QueryParam("search"))
	status := c.QueryParam("status")

	where := []string{"1=1"}
	args := []any{}
	if search != "" {
		args = append(args, "%"+strings.ToLower(search)+"%")
		where = append(where, fmt.Sprintf(`(lower(m.hostname) LIKE $%d OR EXISTS (SELECT 1 FROM machine_assignments a
			JOIN employees e ON e.employee_id = a.employee_id WHERE a.machine_uuid = m.id AND a.status <> 'removed'
			AND (lower(e.name) LIKE $%d OR lower(e.employee_id) LIKE $%d)))`, len(args), len(args), len(args)))
	}
	// The interval is an int from our own settings row (never user input), so it is written into the
	// SQL. As a bind parameter it broke the count query whenever no filter used it (pgx: "expected 0
	// arguments, got 1").
	overdueSQL := fmt.Sprintf(`(b.last_backup_at IS NULL OR b.last_backup_at < NOW() - make_interval(days => %d))`, s.IntervalDays+1)
	switch status {
	case "ok":
		where = append(where, `b.last_status IN ('ok','partial')`)
	case "failed":
		where = append(where, `b.last_status = 'failed'`)
	case "running":
		where = append(where, `b.last_status = 'running'`)
	case "never":
		where = append(where, `COALESCE(b.last_status,'never') = 'never'`)
	case "overdue":
		where = append(where, overdueSQL)
	}
	cond := strings.Join(where, " AND ")

	var total int
	if err := h.pool.QueryRow(ctx, `SELECT COUNT(*) FROM machines m LEFT JOIN machine_backups b ON b.machine_uuid = m.id
		WHERE `+cond, args...).Scan(&total); err != nil {
		log.Printf("[backup] list count: %v", err)
		return apiErr(c, http.StatusInternalServerError, "Failed to count PCs")
	}
	args = append(args, perPage, (page-1)*perPage)
	rows, err := h.pool.Query(ctx, `
		SELECT m.id::text, m.hostname, m.last_seen_at > NOW() - INTERVAL '90 seconds', m.client_version,
		       COALESCE(b.last_status,'never'), b.last_backup_at, b.last_attempt_at, COALESCE(b.last_error,''),
		       COALESCE(b.last_snapshot_id,''), COALESCE(b.total_bytes,0), COALESCE(b.repo_bytes,0),
		       (SELECT COUNT(*) FROM backup_snapshots s WHERE s.machine_uuid = m.id AND s.status <> 'failed'),
		       `+overdueSQL+`,
		       COALESCE((SELECT kind FROM machine_commands mc WHERE mc.machine_uuid = m.id
		                 AND mc.kind IN ('backup_now','backup_restore') AND mc.status IN ('pending','sent')
		                 ORDER BY mc.created_at DESC LIMIT 1), ''),
		       COALESCE((SELECT array_agg(e.name ORDER BY e.name) FROM machine_assignments a
		                 JOIN employees e ON e.employee_id = a.employee_id
		                 WHERE a.machine_uuid = m.id AND a.status <> 'removed'), '{}'),
		       COALESCE(b.drives_available, '[]'::jsonb), b.drives_selected, b.drives_reported_at
		FROM machines m LEFT JOIN machine_backups b ON b.machine_uuid = m.id
		WHERE `+cond+fmt.Sprintf(` ORDER BY lower(m.hostname) LIMIT $%d OFFSET $%d`, len(args)-1, len(args)), args...)
	if err != nil {
		log.Printf("[backup] list: %v", err)
		return apiErr(c, http.StatusInternalServerError, "Failed to list PCs")
	}
	defer rows.Close()
	data := []backupMachineView{}
	for rows.Next() {
		var v backupMachineView
		if err := rows.Scan(&v.ID, &v.Hostname, &v.Online, &v.ClientVersion, &v.LastStatus, &v.LastBackupAt,
			&v.LastAttemptAt, &v.LastError, &v.LastSnapshotID, &v.TotalBytes, &v.RepoBytes, &v.SnapshotCount,
			&v.Overdue, &v.PendingCommand, &v.Employees, &v.DrivesAvailable, &v.DrivesSelected, &v.DrivesReportedAt); err != nil {
			log.Printf("[backup] list scan: %v", err)
			return apiErr(c, http.StatusInternalServerError, "Failed to read PCs")
		}
		if v.Employees == nil {
			v.Employees = []string{}
		}
		data = append(data, v)
	}

	var summary struct {
		Total     int   `json:"total"`
		Ok        int   `json:"ok"`
		Failed    int   `json:"failed"`
		Never     int   `json:"never"`
		Overdue   int   `json:"overdue"`
		RepoBytes int64 `json:"repoBytes"`
	}
	_ = h.pool.QueryRow(ctx, `SELECT COUNT(*),
		COUNT(*) FILTER (WHERE b.last_status IN ('ok','partial')),
		COUNT(*) FILTER (WHERE b.last_status = 'failed'),
		COUNT(*) FILTER (WHERE COALESCE(b.last_status,'never') = 'never'),
		COUNT(*) FILTER (WHERE `+overdueSQL+`),
		COALESCE(SUM(b.repo_bytes),0)
		FROM machines m LEFT JOIN machine_backups b ON b.machine_uuid = m.id`).
		Scan(&summary.Total, &summary.Ok, &summary.Failed, &summary.Never, &summary.Overdue, &summary.RepoBytes)

	return c.JSON(http.StatusOK, map[string]any{
		"data": data, "page": page, "perPage": perPage, "total": total,
		"totalPages": int(math.Ceil(float64(total) / float64(perPage))),
		"summary":    summary, "settings": s,
	})
}

// Snapshots handles GET /api/v1/backups/:id/snapshots?page=&perPage=.
func (h *BackupHandler) Snapshots(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	page, _ := strconv.Atoi(c.QueryParam("page"))
	perPage, _ := strconv.Atoi(c.QueryParam("perPage"))
	if page < 1 {
		page = 1
	}
	if perPage < 1 || perPage > 100 {
		perPage = 30
	}
	var total int
	_ = h.pool.QueryRow(ctx, `SELECT COUNT(*) FROM backup_snapshots WHERE machine_uuid::text = $1`, c.Param("id")).Scan(&total)
	rows, err := h.pool.Query(ctx, `SELECT id, snapshot_id, status, started_at, ended_at, files_new, files_changed,
		files_total, bytes_added, bytes_total, errors, drives, error
		FROM backup_snapshots WHERE machine_uuid::text = $1 ORDER BY ended_at DESC LIMIT $2 OFFSET $3`,
		c.Param("id"), perPage, (page-1)*perPage)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to list backups")
	}
	defer rows.Close()
	type snap struct {
		ID           int64     `json:"id"`
		SnapshotID   string    `json:"snapshotId"`
		Status       string    `json:"status"`
		StartedAt    time.Time `json:"startedAt"`
		EndedAt      time.Time `json:"endedAt"`
		FilesNew     int64     `json:"filesNew"`
		FilesChanged int64     `json:"filesChanged"`
		FilesTotal   int64     `json:"filesTotal"`
		BytesAdded   int64     `json:"bytesAdded"`
		BytesTotal   int64     `json:"bytesTotal"`
		Errors       int       `json:"errors"`
		Drives       string    `json:"drives"`
		Error        string    `json:"error"`
	}
	data := []snap{}
	for rows.Next() {
		var s snap
		if err := rows.Scan(&s.ID, &s.SnapshotID, &s.Status, &s.StartedAt, &s.EndedAt, &s.FilesNew, &s.FilesChanged,
			&s.FilesTotal, &s.BytesAdded, &s.BytesTotal, &s.Errors, &s.Drives, &s.Error); err == nil {
			data = append(data, s)
		}
	}
	return c.JSON(http.StatusOK, map[string]any{
		"data": data, "page": page, "perPage": perPage, "total": total,
		"totalPages": int(math.Ceil(float64(total) / float64(perPage))),
	})
}

// ─── Admin: browse / download (server-side restic) ──────────────────────────

// resticCmd prepares the server's restic against a PC's local repository.
func (h *BackupHandler) resticCmd(ctx context.Context, mid string, args ...string) (*exec.Cmd, error) {
	pw, ready, err := h.repoPassword(ctx, mid)
	if err != nil {
		return nil, err
	}
	if !ready {
		return nil, errors.New("this PC has no backup yet")
	}
	cmd := exec.CommandContext(ctx, h.restic, args...)
	cmd.Env = append(os.Environ(),
		"RESTIC_REPOSITORY="+h.repoDir(mid),
		"RESTIC_PASSWORD="+pw,
		"RESTIC_CACHE_DIR="+filepath.Join(h.dir, ".cache"),
	)
	return cmd, nil
}

// cleanSnapshotPath normalises a restic path ("/C/Users/x"). Rejects anything odd.
func cleanSnapshotPath(p string) (string, bool) {
	p = strings.ReplaceAll(strings.TrimSpace(p), "\\", "/")
	if p == "" {
		p = "/"
	}
	if !strings.HasPrefix(p, "/") || strings.ContainsAny(p, "\x00\r\n") {
		return "", false
	}
	return path.Clean(p), true
}

// Browse handles GET /api/v1/backups/:id/snapshots/:snap/ls?path=/C/Users.
func (h *BackupHandler) Browse(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	snap := c.Param("snap")
	p, ok := cleanSnapshotPath(c.QueryParam("path"))
	if !snapshotIDRe.MatchString(snap) || !ok {
		return apiErr(c, http.StatusBadRequest, "Invalid snapshot or path")
	}
	ctx, cancel := context.WithTimeout(c.Request().Context(), 2*time.Minute)
	defer cancel()
	cmd, err := h.resticCmd(ctx, c.Param("id"), "ls", "--json", "--no-lock", snap, p)
	if err != nil {
		return apiErr(c, http.StatusConflict, err.Error())
	}
	out, err := cmd.Output()
	if err != nil {
		msg := err.Error()
		var ee *exec.ExitError
		if errors.As(err, &ee) && len(ee.Stderr) > 0 {
			msg = strings.TrimSpace(string(ee.Stderr))
		}
		return apiErr(c, http.StatusBadGateway, "restic ls failed: "+clip(msg, 500))
	}
	type node struct {
		Name  string    `json:"name"`
		Type  string    `json:"type"` // file | dir | symlink
		Path  string    `json:"path"`
		Size  int64     `json:"size"`
		Mtime time.Time `json:"mtime"`
	}
	entries := []node{}
	sc := bufio.NewScanner(strings.NewReader(string(out)))
	sc.Buffer(make([]byte, 1<<20), 1<<20)
	for sc.Scan() {
		var n struct {
			node
			StructType string `json:"struct_type"`
		}
		if json.Unmarshal(sc.Bytes(), &n) != nil || n.StructType != "node" {
			continue
		}
		// restic prints the listed directory itself too; keep only its direct children.
		if path.Clean(n.Path) == p || path.Dir(n.Path) != p {
			continue
		}
		entries = append(entries, n.node)
	}
	return c.JSON(http.StatusOK, map[string]any{"path": p, "entries": entries})
}

// Download handles GET /api/v1/backups/:id/snapshots/:snap/download?path=&dir=1 — a file as-is,
// a folder as a .zip (restic dump --archive zip), streamed.
func (h *BackupHandler) Download(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	snap := c.Param("snap")
	p, ok := cleanSnapshotPath(c.QueryParam("path"))
	if !snapshotIDRe.MatchString(snap) || !ok || p == "/" {
		return apiErr(c, http.StatusBadRequest, "Invalid snapshot or path")
	}
	isDir := c.QueryParam("dir") == "1"
	args := []string{"dump", "--no-lock"}
	name := path.Base(p)
	if isDir {
		args = append(args, "--archive", "zip")
		name += ".zip"
	}
	args = append(args, snap, p)
	cmd, err := h.resticCmd(c.Request().Context(), c.Param("id"), args...)
	if err != nil {
		return apiErr(c, http.StatusConflict, err.Error())
	}
	var stderr strings.Builder
	cmd.Stderr = &stderr
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "restic not available")
	}
	if err := cmd.Start(); err != nil {
		return apiErr(c, http.StatusInternalServerError, "restic not available: "+err.Error())
	}
	// Peek the first bytes so a failure (wrong path) still answers with a proper error.
	br := bufio.NewReaderSize(stdout, 64<<10)
	if _, perr := br.Peek(1); perr != nil {
		_ = cmd.Wait()
		return apiErr(c, http.StatusNotFound, "Not found in this backup: "+clip(strings.TrimSpace(stderr.String()), 400))
	}
	c.Response().Header().Set(echo.HeaderContentType, "application/octet-stream")
	c.Response().Header().Set(echo.HeaderContentDisposition, fmt.Sprintf(`attachment; filename=%q`, name))
	c.Response().WriteHeader(http.StatusOK)
	_, _ = br.WriteTo(c.Response())
	if err := cmd.Wait(); err != nil {
		log.Printf("[backup] dump %s %s %s: %v %s", c.Param("id"), snap, p, err, stderr.String())
	}
	return nil
}

// ─── Admin: commands ────────────────────────────────────────────────────────

func (h *BackupHandler) queueCommand(c echo.Context, mid, kind, payload string) error {
	ctx := c.Request().Context()
	var exists bool
	if err := h.pool.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machines WHERE id::text=$1)`, mid).Scan(&exists); err != nil || !exists {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	if kind == "backup_now" {
		var pending bool
		_ = h.pool.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machine_commands WHERE machine_uuid::text=$1
			AND kind='backup_now' AND status IN ('pending','sent'))`, mid).Scan(&pending)
		if pending {
			return c.JSON(http.StatusOK, map[string]string{"status": "already_queued"})
		}
	}
	userID, _ := c.Get("user_id").(string)
	if _, err := h.pool.Exec(ctx, `INSERT INTO machine_commands (machine_uuid, kind, target_user, secret)
		VALUES ($1::uuid, $2, $3, $4)`, mid, kind, clip("web:"+userID, 120), payload); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to queue the command: "+err.Error())
	}
	h.machines.notify(mid)
	return c.JSON(http.StatusOK, map[string]string{"status": "queued"})
}

// BackupNow handles POST /api/v1/backups/:id/backup-now.
func (h *BackupHandler) BackupNow(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	return h.queueCommand(c, c.Param("id"), "backup_now", "")
}

// Restore handles POST /api/v1/backups/:id/restore {snapshotId, path, type, target}. target empty =
// C:\AlphaRestore\<date> on the PC (nothing overwritten); "original" = put files back in place.
func (h *BackupHandler) Restore(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	source := c.Param("id") // the PC the backup belongs to
	var req struct {
		SnapshotID string `json:"snapshotId"`
		Path       string `json:"path"`
		Type       string `json:"type"` // file | dir (a whole drive is a dir: "/C")
		Target     string `json:"target"`
		// TargetMachineID: restore onto ANOTHER PC (e.g. the same PC after Windows was reinstalled,
		// which registers as a new machine). Empty = the PC the backup came from.
		TargetMachineID string `json:"targetMachineId"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	p, ok := cleanSnapshotPath(req.Path)
	if !snapshotIDRe.MatchString(req.SnapshotID) || !ok || p == "/" {
		return apiErr(c, http.StatusBadRequest, "Pick a snapshot and a drive, folder or file to restore")
	}
	target := strings.TrimSpace(req.Target)
	if target != "" && target != "original" &&
		!regexp.MustCompile(`^[A-Za-z]:\\[^<>"|?*\x00-\x1f]*$`).MatchString(target) {
		return apiErr(c, http.StatusBadRequest, `Target must be empty, "original" or a folder like D:\Restore`)
	}
	if req.Type != "file" && req.Type != "dir" {
		return apiErr(c, http.StatusBadRequest, `type must be "file" or "dir"`)
	}
	isDriveRoot := len(strings.Split(strings.Trim(p, "/"), "/")) == 1
	if isDriveRoot && req.Type != "dir" {
		return apiErr(c, http.StatusBadRequest, "A whole drive is restored as a folder")
	}
	payload := map[string]string{"snapshotId": req.SnapshotID, "path": p, "type": req.Type, "target": target}

	runOn := source
	dest := strings.TrimSpace(req.TargetMachineID)
	if dest != "" && dest != source {
		pw, ready, err := h.repoPassword(ctx, source)
		if err != nil {
			return apiErr(c, http.StatusInternalServerError, "Backup repository unavailable")
		}
		if !ready {
			return apiErr(c, http.StatusConflict, "That PC has no backup yet")
		}
		var active bool
		if err := h.pool.QueryRow(ctx, `SELECT status = 'active' FROM machines WHERE id::text=$1`, dest).Scan(&active); err != nil || !active {
			return apiErr(c, http.StatusNotFound, "Target PC not found or disabled")
		}
		raw := make([]byte, 32)
		if _, err := rand.Read(raw); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to create the restore grant")
		}
		token := hex.EncodeToString(raw)
		userID, _ := c.Get("user_id").(string)
		var by any
		if userID != "" {
			by = userID
		}
		if _, err := h.pool.Exec(ctx, `INSERT INTO backup_import_grants (token_hash, source_machine, target_machine, expires_at, created_by)
			VALUES ($1, $2::uuid, $3::uuid, NOW() + INTERVAL '72 hours', $4::uuid)`, hashToken(token), source, dest, by); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to create the restore grant: "+err.Error())
		}
		payload["repoPath"] = "/api/v1/backup/import/" + token + "/"
		payload["repoPassword"] = pw
		payload["sourcePc"] = source
		runOn = dest
	}
	raw, _ := json.Marshal(payload)
	return h.queueCommand(c, runOn, "backup_restore", string(raw))
}

// ─── Daily prune ────────────────────────────────────────────────────────────

// StartPrune runs `restic forget --keep-last N --prune` on every repository once a day at
// BACKUP_PRUNE_HOUR_UTC, one repository at a time (bounded work, Scale rule).
func (h *BackupHandler) StartPrune(ctx context.Context) {
	if h.pruneHourUTC < 0 || h.pruneHourUTC > 23 {
		log.Println("[backup] daily prune off")
		return
	}
	go func() {
		for {
			now := time.Now().UTC()
			next := time.Date(now.Year(), now.Month(), now.Day(), h.pruneHourUTC, 0, 0, 0, time.UTC)
			if !next.After(now) {
				next = next.Add(24 * time.Hour)
			}
			select {
			case <-ctx.Done():
				return
			case <-time.After(time.Until(next)):
			}
			h.pruneAll(ctx)
		}
	}()
}

func (h *BackupHandler) pruneAll(ctx context.Context) {
	s, err := h.loadSettings(ctx)
	if err != nil {
		return
	}
	rows, err := h.pool.Query(ctx, `SELECT machine_uuid::text FROM machine_backups WHERE repo_ready
		AND (last_status <> 'running' OR last_attempt_at < NOW() - INTERVAL '24 hours')`) // a run cut off by a PC restart never reports back
	if err != nil {
		return
	}
	ids := []string{}
	for rows.Next() {
		var id string
		if rows.Scan(&id) == nil {
			ids = append(ids, id)
		}
	}
	rows.Close()
	for _, mid := range ids {
		if ctx.Err() != nil {
			return
		}
		pctx, cancel := context.WithTimeout(ctx, 2*time.Hour)
		if cmd, err := h.resticCmd(pctx, mid, "unlock"); err == nil {
			_ = cmd.Run() // removes stale locks only
		}
		cmd, err := h.resticCmd(pctx, mid, "forget", "--keep-last", strconv.Itoa(s.KeepLast), "--prune")
		if err == nil {
			if out, err := cmd.CombinedOutput(); err != nil {
				log.Printf("[backup] prune %s: %v %s", mid, err, clip(string(out), 500))
			}
		}
		cancel()
		h.refreshRepoSize(mid)
	}
	log.Printf("[backup] daily prune done (%d repositories, keep last %d)", len(ids), s.KeepLast)
}
