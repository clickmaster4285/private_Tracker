package handlers

// Per-employee / per-PC DLP rule sets (migration 091).
//
// Nothing is blocked by default. A rule set = switches + its own allowed websites + its own
// allowed apps. Attach sets to employees and/or PCs; when a PC pulls its policy the server
// picks: signed-in employee's set → else the PC's set → else org defaults (Runtime Policies).
// The chosen set replaces lockdown / allow lists / clientFlags in that device's bundle.

import (
	"context"
	"encoding/json"
	"errors"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

// RuleSetSwitchKeys are the switches a rule set can turn on (bundle clientFlags names).
var RuleSetSwitchKeys = []string{
	// Blocking
	"usbBlock", "downloadBlock", "uploadBlock", "networkLockdown", "appBlock", "webBlock",
	"portBlock", "deleteBlock", "startupBlock", "singleSession",
	"faceVerify", "screenGuard", "cameraGate", "loginReboot", "logonHours", "policyGate",
	// Monitoring
	"screenshots", "webcam", "liveStream", "antivirus",
}

// RuleSetHandler serves /api/v1/dlp/rule-sets and the overlay used by policy pulls.
type RuleSetHandler struct {
	pool *pgxpool.Pool
	dlp  *services.DlpService
}

func NewRuleSetHandler(pool *pgxpool.Pool, dlp *services.DlpService) *RuleSetHandler {
	return &RuleSetHandler{pool: pool, dlp: dlp}
}

type ruleSetApp struct {
	Path      string `json:"path"`
	Publisher string `json:"publisher"`
	Product   string `json:"product"`
	Sha256    string `json:"sha256"`
}

type ruleSet struct {
	ID            int             `json:"id"`
	Name          string          `json:"name"`
	Description   string          `json:"description"`
	Switches      map[string]bool `json:"switches"`
	AllowHosts    []string        `json:"allowHosts"`
	AllowApps     []ruleSetApp    `json:"allowApps"`
	EmployeeCount int             `json:"employeeCount"`
	MachineCount  int             `json:"machineCount"`
	UpdatedAt     time.Time       `json:"updatedAt"`
}

type ruleSetRequest struct {
	Name        string          `json:"name"`
	Description string          `json:"description"`
	Switches    map[string]bool `json:"switches"`
	AllowHosts  []string        `json:"allowHosts"`
	AllowApps   []ruleSetApp    `json:"allowApps"`
}

func (h *RuleSetHandler) userID(c echo.Context) string {
	if v, ok := c.Get("user_id").(string); ok {
		return v
	}
	return ""
}

// ─── CRUD ───────────────────────────────────────────────────────────────────

// List handles GET /api/v1/dlp/rule-sets.
func (h *RuleSetHandler) List(c echo.Context) error {
	rows, err := h.pool.Query(c.Request().Context(), `
		SELECT s.id, s.name, s.description, s.switches, s.allow_hosts, s.allow_apps, s.updated_at,
		       (SELECT COUNT(*) FROM employees e WHERE e.dlp_rule_set_id = s.id AND e.deleted_at IS NULL),
		       (SELECT COUNT(*) FROM machines m WHERE m.dlp_rule_set_id = s.id)
		FROM dlp_rule_sets s ORDER BY lower(s.name)`)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to list rule sets: "+err.Error())
	}
	defer rows.Close()
	out := []ruleSet{}
	for rows.Next() {
		var r ruleSet
		var sw, apps []byte
		if err := rows.Scan(&r.ID, &r.Name, &r.Description, &sw, &r.AllowHosts, &apps, &r.UpdatedAt,
			&r.EmployeeCount, &r.MachineCount); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to read rule sets")
		}
		r.Switches = normalizeSwitches(sw)
		_ = json.Unmarshal(apps, &r.AllowApps)
		if r.AllowApps == nil {
			r.AllowApps = []ruleSetApp{}
		}
		if r.AllowHosts == nil {
			r.AllowHosts = []string{}
		}
		out = append(out, r)
	}
	return c.JSON(http.StatusOK, map[string]any{"ruleSets": out, "switchKeys": RuleSetSwitchKeys})
}

// Create handles POST /api/v1/dlp/rule-sets.
func (h *RuleSetHandler) Create(c echo.Context) error {
	req, err := h.bindRequest(c)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, err.Error())
	}
	sw, apps := mustJSON(req.Switches), mustJSON(req.AllowApps)
	var id int
	err = h.pool.QueryRow(c.Request().Context(), `
		INSERT INTO dlp_rule_sets (name, description, switches, allow_hosts, allow_apps)
		VALUES ($1,$2,$3,$4,$5) RETURNING id`,
		req.Name, req.Description, sw, req.AllowHosts, apps).Scan(&id)
	if err != nil {
		if strings.Contains(err.Error(), "idx_dlp_rule_sets_name") {
			return apiErr(c, http.StatusConflict, "A rule set with this name already exists")
		}
		return apiErr(c, http.StatusInternalServerError, "Failed to create rule set: "+err.Error())
	}
	return c.JSON(http.StatusCreated, map[string]int{"id": id})
}

// Update handles PUT /api/v1/dlp/rule-sets/:id. PCs using the set re-pull at once.
func (h *RuleSetHandler) Update(c echo.Context) error {
	id, err := strconv.Atoi(c.Param("id"))
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid id")
	}
	req, err := h.bindRequest(c)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, err.Error())
	}
	tag, err := h.pool.Exec(c.Request().Context(), `
		UPDATE dlp_rule_sets SET name=$2, description=$3, switches=$4, allow_hosts=$5, allow_apps=$6,
		       updated_at=NOW()
		WHERE id=$1`, id, req.Name, req.Description, mustJSON(req.Switches), req.AllowHosts, mustJSON(req.AllowApps))
	if err != nil {
		if strings.Contains(err.Error(), "idx_dlp_rule_sets_name") {
			return apiErr(c, http.StatusConflict, "A rule set with this name already exists")
		}
		return apiErr(c, http.StatusInternalServerError, "Failed to update rule set: "+err.Error())
	}
	if tag.RowsAffected() == 0 {
		return apiErr(c, http.StatusNotFound, "Rule set not found")
	}
	h.dlp.PublishNow(c.Request().Context(), h.userID(c))
	return c.JSON(http.StatusOK, map[string]string{"status": "saved"})
}

// Delete handles DELETE /api/v1/dlp/rule-sets/:id. Employees/PCs using it fall back.
func (h *RuleSetHandler) Delete(c echo.Context) error {
	id, err := strconv.Atoi(c.Param("id"))
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid id")
	}
	tag, err := h.pool.Exec(c.Request().Context(), `DELETE FROM dlp_rule_sets WHERE id=$1`, id)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to delete rule set")
	}
	if tag.RowsAffected() == 0 {
		return apiErr(c, http.StatusNotFound, "Rule set not found")
	}
	h.dlp.PublishNow(c.Request().Context(), h.userID(c))
	return c.NoContent(http.StatusNoContent)
}

func (h *RuleSetHandler) bindRequest(c echo.Context) (*ruleSetRequest, error) {
	var req ruleSetRequest
	if err := c.Bind(&req); err != nil {
		return nil, errors.New("invalid request body")
	}
	req.Name = strings.TrimSpace(req.Name)
	if req.Name == "" {
		return nil, errors.New("name is required")
	}
	req.Description = strings.TrimSpace(req.Description)
	// Keep only known switches.
	clean := map[string]bool{}
	for _, k := range RuleSetSwitchKeys {
		clean[k] = req.Switches[k]
	}
	req.Switches = clean
	req.AllowHosts = cleanHosts(req.AllowHosts)
	apps := make([]ruleSetApp, 0, len(req.AllowApps))
	for _, a := range req.AllowApps {
		a.Path, a.Publisher = strings.TrimSpace(a.Path), strings.TrimSpace(a.Publisher)
		a.Product, a.Sha256 = strings.TrimSpace(a.Product), strings.ToLower(strings.TrimSpace(a.Sha256))
		if a.Path != "" || a.Publisher != "" || a.Sha256 != "" {
			apps = append(apps, a)
		}
	}
	req.AllowApps = apps
	return &req, nil
}

// ─── Assignments ────────────────────────────────────────────────────────────

// Assignments handles GET /api/v1/dlp/rule-set-assignments.
func (h *RuleSetHandler) Assignments(c echo.Context) error {
	ctx := c.Request().Context()
	type emp struct {
		EmployeeID string `json:"employeeId"`
		Name       string `json:"name"`
		Department string `json:"department"`
		RuleSetID  *int   `json:"ruleSetId"`
	}
	type mach struct {
		ID        string `json:"id"`
		Hostname  string `json:"hostname"`
		IPs       string `json:"ipAddresses"`
		RuleSetID *int   `json:"ruleSetId"`
	}
	emps := []emp{}
	rows, err := h.pool.Query(ctx, `
		SELECT e.employee_id, e.name, COALESCE(d.name,''), e.dlp_rule_set_id
		FROM employees e LEFT JOIN departments d ON d.id = e.department_id
		WHERE e.deleted_at IS NULL ORDER BY lower(e.name)`)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to list employees: "+err.Error())
	}
	for rows.Next() {
		var e emp
		if err := rows.Scan(&e.EmployeeID, &e.Name, &e.Department, &e.RuleSetID); err == nil {
			emps = append(emps, e)
		}
	}
	rows.Close()
	machs := []mach{}
	rows, err = h.pool.Query(ctx, `SELECT id, hostname, ip_addresses, dlp_rule_set_id FROM machines ORDER BY lower(hostname)`)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to list PCs")
	}
	for rows.Next() {
		var m mach
		if err := rows.Scan(&m.ID, &m.Hostname, &m.IPs, &m.RuleSetID); err == nil {
			machs = append(machs, m)
		}
	}
	rows.Close()
	return c.JSON(http.StatusOK, map[string]any{"employees": emps, "machines": machs})
}

type assignRequest struct {
	RuleSetID *int `json:"ruleSetId"` // null = no set (org defaults)
}

// AssignEmployee handles PUT /api/v1/dlp/rule-set-assignments/employee/:employeeId.
func (h *RuleSetHandler) AssignEmployee(c echo.Context) error {
	var req assignRequest
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	tag, err := h.pool.Exec(c.Request().Context(),
		`UPDATE employees SET dlp_rule_set_id=$2 WHERE employee_id=$1 AND deleted_at IS NULL`,
		c.Param("employeeId"), req.RuleSetID)
	return h.finishAssign(c, tag.RowsAffected(), err, "Employee")
}

// AssignMachine handles PUT /api/v1/dlp/rule-set-assignments/machine/:id.
func (h *RuleSetHandler) AssignMachine(c echo.Context) error {
	var req assignRequest
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	tag, err := h.pool.Exec(c.Request().Context(),
		`UPDATE machines SET dlp_rule_set_id=$2 WHERE id=$1`, c.Param("id"), req.RuleSetID)
	return h.finishAssign(c, tag.RowsAffected(), err, "PC")
}

func (h *RuleSetHandler) finishAssign(c echo.Context, rows int64, err error, what string) error {
	if err != nil {
		if strings.Contains(err.Error(), "foreign key") {
			return apiErr(c, http.StatusBadRequest, "Rule set not found")
		}
		return apiErr(c, http.StatusInternalServerError, "Failed to assign: "+err.Error())
	}
	if rows == 0 {
		return apiErr(c, http.StatusNotFound, what+" not found")
	}
	h.dlp.PublishNow(c.Request().Context(), h.userID(c))
	return c.JSON(http.StatusOK, map[string]string{"status": "assigned"})
}

// ─── Overlay (policy pull) ──────────────────────────────────────────────────

// Overlay lays the effective rule set over one device's bundle: the employee's set, else
// the PC's set. Returns applied=false when neither has one (org defaults stay).
func (h *RuleSetHandler) Overlay(ctx context.Context, employeeID, machineID string, bundle json.RawMessage) (json.RawMessage, bool, error) {
	var sw, apps []byte
	var hosts []string
	err := h.pool.QueryRow(ctx, `
		SELECT s.switches, s.allow_hosts, s.allow_apps
		FROM dlp_rule_sets s
		WHERE s.id = COALESCE(
			(SELECT e.dlp_rule_set_id FROM employees e WHERE e.employee_id = $1 AND e.deleted_at IS NULL),
			(SELECT m.dlp_rule_set_id FROM employee_devices d
			   JOIN machines m ON lower(m.hostname) = lower(d.device_name)
			  WHERE d.employee_id = $1 AND d.machine_id = $2 AND d.revoked_at IS NULL
			    AND m.dlp_rule_set_id IS NOT NULL
			  ORDER BY d.last_seen_at DESC LIMIT 1))`,
		employeeID, machineID).Scan(&sw, &hosts, &apps)
	if errors.Is(err, pgx.ErrNoRows) {
		return bundle, false, nil
	}
	if err != nil {
		return bundle, false, err
	}

	var m map[string]json.RawMessage
	if err := json.Unmarshal(bundle, &m); err != nil {
		return bundle, false, err
	}
	switches := normalizeSwitches(sw)
	flags := map[string]bool{"dlpEnabled": true}
	for k, v := range switches {
		flags[k] = v
	}
	// Wearable detection (watch / earbuds) is org-wide only: carry the org bundle's published values so a
	// rule set never turns "off" into "on" by omitting them (a missing key means on at the PC).
	var orgFlags map[string]json.RawMessage
	if raw, ok := m["clientFlags"]; ok {
		_ = json.Unmarshal(raw, &orgFlags)
	}
	for _, k := range []string{"screenguardWatch", "screenguardEarbuds", "clockSync", "screenCaptureBlock"} {
		var v bool
		if raw, ok := orgFlags[k]; ok && json.Unmarshal(raw, &v) == nil {
			flags[k] = v
		}
	}
	// Older trackers only know "fileTransferBlock" (+ DLP rules); keep it in step.
	flags["fileTransferBlock"] = switches["downloadBlock"] || switches["uploadBlock"]
	var appList []ruleSetApp
	_ = json.Unmarshal(apps, &appList)
	wireApps := make([]map[string]any, 0, len(appList))
	for _, a := range appList {
		w := map[string]any{}
		for k, v := range map[string]string{"publisher": a.Publisher, "product": a.Product, "sha256": a.Sha256, "path": a.Path} {
			if v != "" {
				w[k] = v
			}
		}
		wireApps = append(wireApps, w)
	}
	if hosts == nil {
		hosts = []string{}
	}
	m["lockdown"] = mustJSON(switches["networkLockdown"])
	m["allow"] = mustJSON(map[string]any{"hosts": hosts, "apps": wireApps})
	m["clientFlags"] = mustJSON(flags)
	out, err := json.Marshal(m)
	if err != nil {
		return bundle, false, err
	}
	return out, true, nil
}

// ─── helpers ────────────────────────────────────────────────────────────────

func normalizeSwitches(raw []byte) map[string]bool {
	var in map[string]bool
	_ = json.Unmarshal(raw, &in)
	out := make(map[string]bool, len(RuleSetSwitchKeys))
	for _, k := range RuleSetSwitchKeys {
		out[k] = in[k]
	}
	return out
}

func mustJSON(v any) []byte {
	b, _ := json.Marshal(v)
	return b
}

// cleanHosts keeps bare host names: strips scheme, path, port; lowercases; de-dupes.
func cleanHosts(in []string) []string {
	seen := map[string]bool{}
	out := []string{}
	for _, raw := range in {
		h := strings.ToLower(strings.TrimSpace(raw))
		if h == "" {
			continue
		}
		if strings.Contains(h, "://") {
			if u, err := url.Parse(h); err == nil {
				h = u.Host
			}
		}
		if i := strings.IndexAny(h, "/?#"); i >= 0 {
			h = h[:i]
		}
		if i := strings.LastIndex(h, ":"); i >= 0 && !strings.Contains(h[i+1:], ".") {
			h = h[:i]
		}
		h = strings.Trim(h, ".")
		if h != "" && !seen[h] && len(out) < 500 {
			seen[h] = true
			out = append(out, h)
		}
	}
	return out
}
