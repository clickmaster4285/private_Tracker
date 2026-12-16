package handlers

// Offline Windows + Microsoft Defender update source (migration 127, services.OSUpdateService).
//
// Machine token:      GET  /machines/self/os-updates/manifest?build=&family=&arch=
//                     GET  /machines/self/os-updates/file/:id        (Range supported)
//                     POST /machines/self/os-updates/report
// JWT (os-updates):   GET  /os-updates?search=&state=&page=&perPage=   files on the server + every PC
//                     GET  /os-updates/:id/installs                    what one PC did with each file
//
// The files themselves are copied into OS_UPDATES_DIR by an administrator (see the service).

import (
	"errors"
	"fmt"
	"log"
	"math"
	"net/http"
	"os"
	"strconv"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

const osUpdatePermission = "os-updates"

// OSUpdateHandler serves the update files to the PCs and their state to the web.
type OSUpdateHandler struct {
	pool          *pgxpool.Pool
	svc           *services.OSUpdateService
	access        *services.AccessChecker
	slots         chan struct{} // PCs downloading at once; full → 429 + Retry-After
	retryAfterSec int
	checkEveryMin int
}

// NewOSUpdateHandler builds the handler. maxConcurrent ≤ 0 → 8, retryAfterSec ≤ 0 → 120,
// checkEveryMin ≤ 0 → 30 (how often a PC asks for the file list).
func NewOSUpdateHandler(pool *pgxpool.Pool, svc *services.OSUpdateService, access *services.AccessChecker,
	maxConcurrent, retryAfterSec, checkEveryMin int) *OSUpdateHandler {
	if maxConcurrent <= 0 {
		maxConcurrent = 8
	}
	if retryAfterSec <= 0 {
		retryAfterSec = 120
	}
	if checkEveryMin <= 0 {
		checkEveryMin = 30
	}
	return &OSUpdateHandler{pool: pool, svc: svc, access: access,
		slots: make(chan struct{}, maxConcurrent), retryAfterSec: retryAfterSec, checkEveryMin: checkEveryMin}
}

// ─── PC side (machine token) ────────────────────────────────────────────────

type osUpdateFileView struct {
	ID         int64     `json:"id"`
	Kind       string    `json:"kind"`
	Name       string    `json:"name"`
	KB         string    `json:"kb"`
	Arch       string    `json:"arch"`
	Family     string    `json:"family"`
	Build      string    `json:"build"`
	Size       int64     `json:"size"`
	SHA256     string    `json:"sha256"`
	ModifiedAt time.Time `json:"modifiedAt"`
}

func osUpdateView(f services.OSUpdateFile) osUpdateFileView {
	return osUpdateFileView{ID: f.ID, Kind: f.Kind, Name: f.Name, KB: f.KB, Arch: f.Arch, Family: f.Family,
		Build: f.Build, Size: f.Size, SHA256: f.SHA256, ModifiedAt: f.ModTime}
}

// MachineManifest handles GET /api/v1/machines/self/os-updates/manifest.
func (h *OSUpdateHandler) MachineManifest(c echo.Context) error {
	def, win, rev := h.svc.For(clip(c.QueryParam("build"), 8), clip(c.QueryParam("family"), 4), c.QueryParam("arch"))
	resp := map[string]any{"rev": rev, "checkEveryMin": h.checkEveryMin, "defender": nil}
	if def != nil {
		resp["defender"] = osUpdateView(*def)
	}
	views := make([]osUpdateFileView, 0, len(win))
	for _, f := range win {
		views = append(views, osUpdateView(f))
	}
	resp["windows"] = views
	return c.JSON(http.StatusOK, resp)
}

// MachineFile handles GET /api/v1/machines/self/os-updates/file/:id. The PC checks size and
// SHA-256 against the manifest, so a file replaced half-way through a download is thrown away.
func (h *OSUpdateHandler) MachineFile(c echo.Context) error {
	id, err := strconv.ParseInt(c.Param("id"), 10, 64)
	if err != nil || id <= 0 {
		return apiErr(c, http.StatusBadRequest, "Invalid file id")
	}
	select {
	case h.slots <- struct{}{}:
		defer func() { <-h.slots }()
	default:
		c.Response().Header().Set("Retry-After", strconv.Itoa(h.retryAfterSec))
		return apiErr(c, http.StatusTooManyRequests, "Update download capacity full; retry after Retry-After seconds")
	}
	f, err := h.svc.Lookup(id)
	if errors.Is(err, services.ErrOSUpdateNotFound) {
		return apiErr(c, http.StatusNotFound, "This update file is no longer on the server")
	}
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not read the updates folder")
	}
	fh, err := os.Open(f.Path())
	if err != nil {
		return apiErr(c, http.StatusNotFound, "This update file is no longer on the server")
	}
	defer fh.Close()
	hd := c.Response().Header()
	hd.Set(echo.HeaderContentType, "application/octet-stream")
	hd.Set("ETag", `"`+f.SHA256+`"`)
	hd.Set("Cache-Control", "private, no-store")
	hd.Set("X-Content-Type-Options", "nosniff")
	http.ServeContent(c.Response(), c.Request(), "", f.ModTime, fh)
	return nil
}

var osUpdateResults = map[string]bool{"installed": true, "already_installed": true, "not_applicable": true, "failed": true}

// MachineReport handles POST /api/v1/machines/self/os-updates/report.
func (h *OSUpdateHandler) MachineReport(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	var r struct {
		OSVersion           string     `json:"osVersion"`
		OSBuild             string     `json:"osBuild"`
		Arch                string     `json:"arch"`
		SignatureVersion    string     `json:"signatureVersion"`
		SignatureUpdatedAt  *time.Time `json:"signatureUpdatedAt"`
		DefenderSHA         string     `json:"defenderSha"`
		DefenderInstalledAt *time.Time `json:"defenderInstalledAt"`
		SourceRev           string     `json:"sourceRev"`
		PendingUpdates      int        `json:"pendingUpdates"`
		FailedUpdates       int        `json:"failedUpdates"`
		PendingReboot       bool       `json:"pendingReboot"`
		Error               string     `json:"error"`
		Installs            []struct {
			SHA256   string `json:"sha256"`
			Name     string `json:"name"`
			Kind     string `json:"kind"`
			KB       string `json:"kb"`
			Result   string `json:"result"`
			ExitCode int64  `json:"exitCode"`
			Detail   string `json:"detail"`
		} `json:"installs"`
	}
	if err := c.Bind(&r); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if r.PendingUpdates < 0 {
		r.PendingUpdates = 0
	}
	if r.FailedUpdates < 0 {
		r.FailedUpdates = 0
	}
	if _, err := h.pool.Exec(ctx, `
		INSERT INTO machine_os_update_status (machine_uuid, os_version, os_build, arch, signature_version,
			signature_updated_at, defender_sha, defender_installed_at, source_rev, pending_updates,
			failed_updates, pending_reboot, last_error, reported_at)
		VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,NOW())
		ON CONFLICT (machine_uuid) DO UPDATE SET os_version=EXCLUDED.os_version, os_build=EXCLUDED.os_build,
			arch=EXCLUDED.arch, signature_version=EXCLUDED.signature_version,
			signature_updated_at=EXCLUDED.signature_updated_at, defender_sha=EXCLUDED.defender_sha,
			defender_installed_at=EXCLUDED.defender_installed_at, source_rev=EXCLUDED.source_rev,
			pending_updates=EXCLUDED.pending_updates, failed_updates=EXCLUDED.failed_updates,
			pending_reboot=EXCLUDED.pending_reboot, last_error=EXCLUDED.last_error, reported_at=NOW()`,
		mid, clip(r.OSVersion, 40), clip(r.OSBuild, 8), clip(r.Arch, 8), clip(r.SignatureVersion, 40),
		r.SignatureUpdatedAt, clip(r.DefenderSHA, 64), r.DefenderInstalledAt, clip(r.SourceRev, 32),
		r.PendingUpdates, r.FailedUpdates, r.PendingReboot, clip(r.Error, 1000)); err != nil {
		log.Printf("[os-updates] report %s: %v", mid, err)
		return apiErr(c, http.StatusInternalServerError, "Failed to save the update report")
	}
	for i, in := range r.Installs {
		if i >= 200 {
			break
		}
		if len(in.SHA256) != 64 || !osUpdateResults[in.Result] {
			continue
		}
		kind := services.OSUpdateKindWindows
		if in.Kind == services.OSUpdateKindDefender {
			kind = services.OSUpdateKindDefender
		}
		if _, err := h.pool.Exec(ctx, `
			INSERT INTO machine_os_update_installs (machine_uuid, file_sha, file_name, kind, kb, result, exit_code, detail, updated_at)
			VALUES ($1,$2,$3,$4,$5,$6,$7,$8,NOW())
			ON CONFLICT (machine_uuid, file_sha) DO UPDATE SET file_name=EXCLUDED.file_name, kind=EXCLUDED.kind,
				kb=EXCLUDED.kb, result=EXCLUDED.result, exit_code=EXCLUDED.exit_code, detail=EXCLUDED.detail,
				updated_at=CASE WHEN machine_os_update_installs.result = EXCLUDED.result
				                THEN machine_os_update_installs.updated_at ELSE NOW() END`,
			mid, strings.ToLower(in.SHA256), clip(in.Name, 200), kind, clip(in.KB, 16), in.Result, in.ExitCode,
			clip(in.Detail, 500)); err != nil {
			log.Printf("[os-updates] report install %s: %v", mid, err)
		}
	}
	return c.JSON(http.StatusOK, map[string]bool{"ok": true})
}

// ─── Web (JWT + RBAC os-updates) ────────────────────────────────────────────

func (h *OSUpdateHandler) allowed(c echo.Context) error {
	userID, _ := c.Get("user_id").(string)
	if h.access == nil {
		return apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	_, _, ok, err := h.access.Check(c.Request().Context(), userID, osUpdatePermission)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !ok {
		return apiErr(c, http.StatusForbidden, "You do not have access to Windows & Antivirus Updates")
	}
	return nil
}

// osUpdateStateSQL is one PC's state. $1 = the revision of the files on the server now.
const osUpdateStateSQL = `CASE
	WHEN s.machine_uuid IS NULL THEN 'never'
	WHEN s.failed_updates > 0 OR s.last_error <> '' THEN 'failed'
	WHEN s.pending_reboot THEN 'restart'
	WHEN s.pending_updates > 0 OR s.source_rev <> $1 THEN 'behind'
	ELSE 'current' END`

type osUpdatePCView struct {
	ID                  string     `json:"id"`
	Hostname            string     `json:"hostname"`
	Online              bool       `json:"online"`
	ClientVersion       string     `json:"clientVersion"`
	Employees           []string   `json:"employees"`
	State               string     `json:"state"` // current | behind | restart | failed | never
	OSVersion           string     `json:"osVersion"`
	OSBuild             string     `json:"osBuild"`
	SignatureVersion    string     `json:"signatureVersion"`
	SignatureUpdatedAt  *time.Time `json:"signatureUpdatedAt"`
	DefenderCurrent     bool       `json:"defenderCurrent"` // has the definition package that is on the server now
	DefenderInstalledAt *time.Time `json:"defenderInstalledAt"`
	InstalledUpdates    int        `json:"installedUpdates"`
	PendingUpdates      int        `json:"pendingUpdates"`
	FailedUpdates       int        `json:"failedUpdates"`
	PendingReboot       bool       `json:"pendingReboot"`
	LastError           string     `json:"lastError"`
	ReportedAt          *time.Time `json:"reportedAt"`
}

// List handles GET /api/v1/os-updates?search=&state=&page=&perPage=.
func (h *OSUpdateHandler) List(c echo.Context) error {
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
	files, rev, settling := h.svc.Files()
	// The x64 definition package: what "definitions current" is measured against for the tiles.
	defSHA := ""
	var newestDef *services.OSUpdateFile
	for i := range files {
		f := files[i]
		if f.Kind == services.OSUpdateKindDefender && (f.Arch == "" || f.Arch == "x64") &&
			(newestDef == nil || f.ModTime.After(newestDef.ModTime)) {
			newestDef = &files[i]
		}
	}
	if newestDef != nil {
		defSHA = newestDef.SHA256
	}

	// $1 (revision) and $2 (definition package) are used by every statement below.
	args := []any{rev, defSHA}
	where := []string{"($1::text IS NOT NULL AND $2::text IS NOT NULL)"}
	if search := strings.TrimSpace(c.QueryParam("search")); search != "" {
		args = append(args, "%"+strings.ToLower(search)+"%")
		where = append(where, fmt.Sprintf(`(lower(m.hostname) LIKE $%d OR EXISTS (SELECT 1 FROM machine_assignments a
			JOIN employees e ON e.employee_id = a.employee_id WHERE a.machine_uuid = m.id AND a.status <> 'removed'
			AND (lower(e.name) LIKE $%d OR lower(e.employee_id) LIKE $%d)))`, len(args), len(args), len(args)))
	}
	switch state := c.QueryParam("state"); state {
	case "current", "behind", "restart", "failed", "never":
		args = append(args, state)
		where = append(where, fmt.Sprintf("(%s) = $%d", osUpdateStateSQL, len(args)))
	}
	cond := strings.Join(where, " AND ")
	const from = ` FROM machines m LEFT JOIN machine_os_update_status s ON s.machine_uuid = m.id WHERE `

	var total int
	if err := h.pool.QueryRow(ctx, `SELECT COUNT(*)`+from+cond, args...).Scan(&total); err != nil {
		log.Printf("[os-updates] list count: %v", err)
		return apiErr(c, http.StatusInternalServerError, "Failed to count PCs")
	}
	listArgs := append(append([]any{}, args...), perPage, (page-1)*perPage)
	rows, err := h.pool.Query(ctx, `
		SELECT m.id::text, m.hostname, m.last_seen_at > NOW() - INTERVAL '90 seconds', m.client_version,
		       COALESCE((SELECT array_agg(e.name ORDER BY e.name) FROM machine_assignments a
		                 JOIN employees e ON e.employee_id = a.employee_id
		                 WHERE a.machine_uuid = m.id AND a.status <> 'removed'), '{}'),
		       `+osUpdateStateSQL+`,
		       COALESCE(s.os_version,''), COALESCE(s.os_build,''), COALESCE(s.signature_version,''),
		       s.signature_updated_at, ($2 <> '' AND COALESCE(s.defender_sha,'') = $2), s.defender_installed_at,
		       (SELECT COUNT(*) FROM machine_os_update_installs i WHERE i.machine_uuid = m.id
		          AND i.kind = 'windows' AND i.result IN ('installed','already_installed')),
		       COALESCE(s.pending_updates,0), COALESCE(s.failed_updates,0), COALESCE(s.pending_reboot,FALSE),
		       COALESCE(s.last_error,''), s.reported_at`+from+cond+
		fmt.Sprintf(` ORDER BY lower(m.hostname) LIMIT $%d OFFSET $%d`, len(listArgs)-1, len(listArgs)), listArgs...)
	if err != nil {
		log.Printf("[os-updates] list: %v", err)
		return apiErr(c, http.StatusInternalServerError, "Failed to list PCs")
	}
	defer rows.Close()
	data := []osUpdatePCView{}
	for rows.Next() {
		var v osUpdatePCView
		if err := rows.Scan(&v.ID, &v.Hostname, &v.Online, &v.ClientVersion, &v.Employees, &v.State, &v.OSVersion,
			&v.OSBuild, &v.SignatureVersion, &v.SignatureUpdatedAt, &v.DefenderCurrent, &v.DefenderInstalledAt,
			&v.InstalledUpdates, &v.PendingUpdates, &v.FailedUpdates, &v.PendingReboot, &v.LastError,
			&v.ReportedAt); err != nil {
			log.Printf("[os-updates] list scan: %v", err)
			return apiErr(c, http.StatusInternalServerError, "Failed to read PCs")
		}
		if v.Employees == nil {
			v.Employees = []string{}
		}
		data = append(data, v)
	}

	var summary struct {
		Total             int `json:"total"`
		Current           int `json:"current"`
		Behind            int `json:"behind"`
		Restart           int `json:"restart"`
		Failed            int `json:"failed"`
		Never             int `json:"never"`
		DefinitionsOld    int `json:"definitionsOld"`    // definitions older than 7 days (or unknown)
		DefinitionsLatest int `json:"definitionsLatest"` // PCs holding the package that is on the server
	}
	if err := h.pool.QueryRow(ctx, `SELECT COUNT(*),
		COUNT(*) FILTER (WHERE st = 'current'), COUNT(*) FILTER (WHERE st = 'behind'),
		COUNT(*) FILTER (WHERE st = 'restart'), COUNT(*) FILTER (WHERE st = 'failed'),
		COUNT(*) FILTER (WHERE st = 'never'),
		COUNT(*) FILTER (WHERE sig IS NULL OR sig < NOW() - INTERVAL '7 days'),
		COUNT(*) FILTER (WHERE latest)
		FROM (SELECT `+osUpdateStateSQL+` AS st, s.signature_updated_at AS sig,
		             ($2 <> '' AND COALESCE(s.defender_sha,'') = $2) AS latest
		      FROM machines m LEFT JOIN machine_os_update_status s ON s.machine_uuid = m.id) x`, rev, defSHA).
		Scan(&summary.Total, &summary.Current, &summary.Behind, &summary.Restart, &summary.Failed,
			&summary.Never, &summary.DefinitionsOld, &summary.DefinitionsLatest); err != nil {
		log.Printf("[os-updates] summary: %v", err)
	}

	views := make([]osUpdateFileView, 0, len(files))
	for _, f := range files {
		views = append(views, osUpdateView(f))
	}
	return c.JSON(http.StatusOK, map[string]any{
		"data": data, "page": page, "perPage": perPage, "total": total,
		"totalPages": int(math.Ceil(float64(total) / float64(perPage))),
		"summary":    summary,
		"source": map[string]any{
			"dir": h.svc.Dir(), "rev": rev, "files": views, "settling": settling, "checkEveryMin": h.checkEveryMin,
		},
	})
}

// Installs handles GET /api/v1/os-updates/:id/installs — what one PC did with each file (newest first).
func (h *OSUpdateHandler) Installs(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	rows, err := h.pool.Query(c.Request().Context(), `
		SELECT file_sha, file_name, kind, kb, result, exit_code, detail, updated_at
		FROM machine_os_update_installs WHERE machine_uuid::text = $1
		ORDER BY updated_at DESC LIMIT 200`, c.Param("id"))
	if err != nil {
		log.Printf("[os-updates] installs: %v", err)
		return apiErr(c, http.StatusInternalServerError, "Failed to load this PC's updates")
	}
	defer rows.Close()
	type install struct {
		SHA256    string    `json:"sha256"`
		Name      string    `json:"name"`
		Kind      string    `json:"kind"`
		KB        string    `json:"kb"`
		Result    string    `json:"result"`
		ExitCode  int64     `json:"exitCode"`
		Detail    string    `json:"detail"`
		UpdatedAt time.Time `json:"updatedAt"`
	}
	out := []install{}
	for rows.Next() {
		var i install
		if err := rows.Scan(&i.SHA256, &i.Name, &i.Kind, &i.KB, &i.Result, &i.ExitCode, &i.Detail, &i.UpdatedAt); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to read this PC's updates")
		}
		out = append(out, i)
	}
	return c.JSON(http.StatusOK, map[string]any{"data": out})
}
