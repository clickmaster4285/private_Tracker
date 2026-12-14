package handlers

// User Logs — everything one employee did, newest first, in ONE list.
//
//   GET /api/v1/user-logs?employeeId=EMP-10002&from=&to=&kinds=&q=&cursor=&limit=   (JWT + RBAC "logs")
//
// One row per event, merged from the tables the PCs already fill:
//   session  session_events       sign-in / sign-out, lock / unlock, power on / off, sleep, idle
//   app      app_sessions         a program was opened (endedAt = when it was closed)
//   web      app_items            a web page was opened, or a file was downloaded in the browser
//   file     app_items            a folder / file was opened in the file manager
//   alert    dlp_alerts           every security alert about this employee (USB, blocked app, disk, …)
//   face     face_verify_events   every face check (verified / failed) on the lock screen
//
// Each source is read through its own (employee_id, time DESC) index with the page limit inside
// the branch, then the branches are merged — so a page costs the same however much history an
// employee has. Paging is by cursor (time, kind, id), never by page number: new events arriving
// while the admin scrolls do not shift or repeat rows.

import (
	"encoding/base64"
	"errors"
	"fmt"
	"net/http"
	"strconv"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

// UserLogsPermission is the RBAC submodule that opens the page (Logs).
const UserLogsPermission = "logs"

const (
	userLogDefaultLimit = 50
	userLogMaxLimit     = 200
)

// userLogKinds: the order is the order the web shows the filter chips in.
var userLogKinds = []string{"session", "app", "web", "file", "alert", "face"}

// userLogBranchSQL: one SELECT per kind, same 9 columns. Placeholders:
//
//	$1 employee id   $2 from (inclusive, NULL = no limit)   $3 to (exclusive, NULL = no limit)
//	$4 cursor time (NULL = first page)   $5 cursor kind   $6 cursor id
//	$7 search pattern for ILIKE (NULL = no search)   $8 rows per branch
//
// %[1]s = time column. The cursor test and the LIMIT sit inside the branch so its index is used.
var userLogBranchSQL = map[string]string{
	"session": `SELECT 'session'::text AS kind, s.id::text AS id, s.event_at AS at, NULL::timestamptz AS ended_at,
			s.event_type AS type, ''::text AS title, s.os_username AS detail, ''::text AS severity, s.machine_id AS machine_id
		FROM session_events s
		WHERE s.employee_id = $1 AND s.deleted_at IS NULL
		  AND ($7::text IS NULL OR s.event_type ILIKE $7 OR s.os_username ILIKE $7)` + userLogWindowSQL("s.event_at", "session", "s.id::text"),

	"app": `SELECT 'app'::text AS kind, a.id::text AS id, a.started_at AS at, a.ended_at AS ended_at,
			'app_opened'::text AS type, COALESCE(NULLIF(a.app_display_name, ''), a.process_name) AS title,
			COALESCE(a.context_label, '') AS detail, ''::text AS severity, a.machine_id AS machine_id
		FROM app_sessions a
		WHERE a.employee_id = $1 AND a.deleted_at IS NULL
		  AND ($7::text IS NULL OR a.app_display_name ILIKE $7 OR a.process_name ILIKE $7 OR COALESCE(a.context_label, '') ILIKE $7)` +
		userLogWindowSQL("a.started_at", "app", "a.id::text"),

	"web": `SELECT 'web'::text AS kind, i.id::text AS id, i.opened_at AS at, i.closed_at AS ended_at,
			CASE WHEN i.item_type = 'browser_download' THEN 'download' ELSE 'web_page' END AS type,
			i.title AS title, COALESCE(NULLIF(i.url, ''), i.domain) AS detail, ''::text AS severity, i.machine_id AS machine_id
		FROM app_items i
		WHERE i.employee_id = $1 AND i.deleted_at IS NULL AND i.item_type IN ('browser_tab', 'browser_download')
		  AND ($7::text IS NULL OR i.title ILIKE $7 OR i.url ILIKE $7 OR i.domain ILIKE $7)` +
		userLogWindowSQL("i.opened_at", "web", "i.id::text"),

	"file": `SELECT 'file'::text AS kind, i.id::text AS id, i.opened_at AS at, i.closed_at AS ended_at,
			CASE WHEN i.action <> '' THEN i.item_type || '_' || i.action ELSE i.item_type END AS type,
			i.title AS title, COALESCE(NULLIF(i.current_path, ''), i.identifier) AS detail, ''::text AS severity, i.machine_id AS machine_id
		FROM app_items i
		WHERE i.employee_id = $1 AND i.deleted_at IS NULL AND i.item_type IN ('folder', 'file', 'file_manager_tab')
		  AND ($7::text IS NULL OR i.title ILIKE $7 OR i.current_path ILIKE $7 OR i.identifier ILIKE $7)` +
		userLogWindowSQL("i.opened_at", "file", "i.id::text"),

	"alert": `SELECT 'alert'::text AS kind, d.id::text AS id, d.occurred_at AS at, NULL::timestamptz AS ended_at,
			d.type AS type, ''::text AS title, d.notes AS detail, d.severity AS severity, d.machine_id AS machine_id
		FROM dlp_alerts d
		WHERE d.employee_id = $1
		  AND ($7::text IS NULL OR d.type ILIKE $7 OR d.notes ILIKE $7)` +
		userLogWindowSQL("d.occurred_at", "alert", "d.id::text"),

	"face": `SELECT 'face'::text AS kind, f.id::text AS id, f.client_created_at AS at, NULL::timestamptz AS ended_at,
			'face_' || f.result AS type, ''::text AS title,
			concat_ws(' · ', NULLIF(f.trigger, ''), NULLIF(f.detail, ''),
				CASE WHEN f.score IS NOT NULL THEN 'score ' || to_char(f.score::numeric, 'FM0.00') END) AS detail,
			''::text AS severity, f.machine_id AS machine_id
		FROM face_verify_events f
		WHERE f.employee_id = $1
		  AND ($7::text IS NULL OR f.result ILIKE $7 OR f.trigger ILIKE $7 OR f.detail ILIKE $7)` +
		userLogWindowSQL("f.client_created_at", "face", "f.id::text"),
}

// userLogWindowSQL: date range + "older than the cursor" + newest first + per-branch limit.
// Order everywhere: time DESC, kind DESC, id DESC (kind and id only break ties of the same instant).
func userLogWindowSQL(timeCol, kind, idExpr string) string {
	return fmt.Sprintf(`
		  AND ($2::timestamptz IS NULL OR %[1]s >= $2)
		  AND ($3::timestamptz IS NULL OR %[1]s < $3)
		  AND ($4::timestamptz IS NULL OR %[1]s < $4
		       OR (%[1]s = $4 AND ('%[2]s' < $5::text OR ('%[2]s' = $5::text AND %[3]s < $6::text))))
		ORDER BY %[1]s DESC, %[3]s DESC
		LIMIT $8`, timeCol, kind, idExpr)
}

// buildUserLogSQL merges the chosen kinds. kinds must come from parseUserLogKinds.
func buildUserLogSQL(kinds []string) string {
	parts := make([]string, 0, len(kinds))
	for _, k := range kinds {
		parts = append(parts, "("+userLogBranchSQL[k]+")")
	}
	return "SELECT kind, id, at, ended_at, type, title, detail, severity, machine_id FROM (\n" +
		strings.Join(parts, "\nUNION ALL\n") +
		"\n) u ORDER BY at DESC, kind DESC, id DESC LIMIT $8"
}

// parseUserLogKinds: "app,web" → those kinds in the fixed order; empty → every kind.
func parseUserLogKinds(raw string) ([]string, error) {
	raw = strings.TrimSpace(raw)
	if raw == "" {
		return append([]string(nil), userLogKinds...), nil
	}
	want := map[string]bool{}
	for _, p := range strings.Split(raw, ",") {
		p = strings.ToLower(strings.TrimSpace(p))
		if p == "" {
			continue
		}
		if _, ok := userLogBranchSQL[p]; !ok {
			return nil, fmt.Errorf("unknown kind %q (use %s)", p, strings.Join(userLogKinds, ", "))
		}
		want[p] = true
	}
	out := make([]string, 0, len(want))
	for _, k := range userLogKinds {
		if want[k] {
			out = append(out, k)
		}
	}
	if len(out) == 0 {
		return append([]string(nil), userLogKinds...), nil
	}
	return out, nil
}

// parseUserLogTime accepts an RFC 3339 instant or a plain date (UTC midnight; endOfDay → the next midnight).
func parseUserLogTime(raw string, endOfDay bool) (*time.Time, error) {
	raw = strings.TrimSpace(raw)
	if raw == "" {
		return nil, nil
	}
	if t, err := time.Parse(time.RFC3339Nano, raw); err == nil {
		return &t, nil
	}
	if t, err := time.Parse("2006-01-02", raw); err == nil {
		if endOfDay {
			t = t.AddDate(0, 0, 1)
		}
		return &t, nil
	}
	return nil, fmt.Errorf("%q is not a date (use 2026-12-14 or 2026-12-14T09:00:00Z)", raw)
}

type userLogCursor struct {
	At   time.Time
	Kind string
	ID   string
}

func encodeUserLogCursor(c userLogCursor) string {
	return base64.RawURLEncoding.EncodeToString(
		[]byte(c.At.UTC().Format(time.RFC3339Nano) + "|" + c.Kind + "|" + c.ID))
}

func decodeUserLogCursor(raw string) (*userLogCursor, error) {
	raw = strings.TrimSpace(raw)
	if raw == "" {
		return nil, nil
	}
	b, err := base64.RawURLEncoding.DecodeString(raw)
	if err != nil {
		return nil, errors.New("invalid cursor")
	}
	parts := strings.SplitN(string(b), "|", 3)
	if len(parts) != 3 || parts[2] == "" {
		return nil, errors.New("invalid cursor")
	}
	if _, ok := userLogBranchSQL[parts[1]]; !ok {
		return nil, errors.New("invalid cursor")
	}
	at, err := time.Parse(time.RFC3339Nano, parts[0])
	if err != nil {
		return nil, errors.New("invalid cursor")
	}
	return &userLogCursor{At: at, Kind: parts[1], ID: parts[2]}, nil
}

// userLogSearchPattern: free text → ILIKE pattern with %, _ and \ taken literally. "" → nil.
func userLogSearchPattern(q string) *string {
	q = strings.TrimSpace(q)
	if q == "" {
		return nil
	}
	if len(q) > 100 {
		q = q[:100]
	}
	p := "%" + strings.NewReplacer(`\`, `\\`, `%`, `\%`, `_`, `\_`).Replace(q) + "%"
	return &p
}

type userLogEntry struct {
	Kind      string     `json:"kind"`
	ID        string     `json:"id"`
	At        time.Time  `json:"at"`
	EndedAt   *time.Time `json:"endedAt"`
	Type      string     `json:"type"`
	Title     string     `json:"title"`
	Detail    string     `json:"detail"`
	Severity  string     `json:"severity"`
	MachineID string     `json:"machineId"`
}

// UserLogHandler serves GET /user-logs.
type UserLogHandler struct {
	pool   *pgxpool.Pool
	access *services.AccessChecker
}

func NewUserLogHandler(pool *pgxpool.Pool, access *services.AccessChecker) *UserLogHandler {
	return &UserLogHandler{pool: pool, access: access}
}

// List handles GET /api/v1/user-logs.
func (h *UserLogHandler) List(c echo.Context) error {
	ctx := c.Request().Context()
	userID, _ := c.Get("user_id").(string)
	if userID == "" {
		return apiErr(c, http.StatusUnauthorized, "Authentication required")
	}
	_, _, ok, err := h.access.Check(ctx, userID, UserLogsPermission)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !ok {
		return apiErr(c, http.StatusForbidden, "You do not have access to Logs")
	}

	emp := strings.TrimSpace(c.QueryParam("employeeId"))
	if emp == "" || len(emp) > 50 {
		return apiErr(c, http.StatusBadRequest, "employeeId is required")
	}
	kinds, err := parseUserLogKinds(c.QueryParam("kinds"))
	if err != nil {
		return apiErr(c, http.StatusBadRequest, err.Error())
	}
	from, err := parseUserLogTime(c.QueryParam("from"), false)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "from: "+err.Error())
	}
	to, err := parseUserLogTime(c.QueryParam("to"), true)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "to: "+err.Error())
	}
	cur, err := decodeUserLogCursor(c.QueryParam("cursor"))
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid cursor")
	}
	limit := userLogDefaultLimit
	if raw := strings.TrimSpace(c.QueryParam("limit")); raw != "" {
		n, err := strconv.Atoi(raw)
		if err != nil || n < 1 {
			return apiErr(c, http.StatusBadRequest, "limit must be a whole number from 1 to "+strconv.Itoa(userLogMaxLimit))
		}
		limit = min(n, userLogMaxLimit)
	}

	var (
		curAt         *time.Time
		curKind, curID string
	)
	if cur != nil {
		curAt, curKind, curID = &cur.At, cur.Kind, cur.ID
	}
	// One row more than the page: its presence means there is a next page.
	rows, err := h.pool.Query(ctx, buildUserLogSQL(kinds),
		emp, from, to, curAt, curKind, curID, userLogSearchPattern(c.QueryParam("q")), limit+1)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load the logs")
	}
	defer rows.Close()
	list := make([]userLogEntry, 0, limit+1)
	for rows.Next() {
		var e userLogEntry
		if err := rows.Scan(&e.Kind, &e.ID, &e.At, &e.EndedAt, &e.Type, &e.Title, &e.Detail, &e.Severity, &e.MachineID); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to load the logs")
		}
		list = append(list, e)
	}
	if err := rows.Err(); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load the logs")
	}

	next := ""
	if len(list) > limit {
		list = list[:limit]
		last := list[len(list)-1]
		next = encodeUserLogCursor(userLogCursor{At: last.At, Kind: last.Kind, ID: last.ID})
	}
	return c.JSON(http.StatusOK, map[string]any{"data": list, "nextCursor": next, "kinds": userLogKinds})
}
