package handlers

import (
	"encoding/csv"
	"fmt"
	"net/http"
	"strconv"
	"time"

	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

// AuditLogPermission is the sidebar module key of the Audit Log page.
const AuditLogPermission = "audit-log"

// AuditHandler serves the Audit Log page: admin actions (audit_log) plus sign-in
// events (auth_login_events), newest first.
type AuditHandler struct {
	repo   *repository.AuditRepo
	access *services.AccessChecker
}

func NewAuditHandler(repo *repository.AuditRepo, access *services.AccessChecker) *AuditHandler {
	return &AuditHandler{repo: repo, access: access}
}

func (h *AuditHandler) allowed(c echo.Context) bool {
	userID, _ := c.Get("user_id").(string)
	if userID == "" {
		_ = apiErr(c, http.StatusUnauthorized, "Authentication required")
		return false
	}
	_, _, ok, err := h.access.Check(c.Request().Context(), userID, AuditLogPermission)
	if err != nil {
		_ = apiErr(c, http.StatusInternalServerError, "Access check failed")
		return false
	}
	if !ok {
		_ = apiErr(c, http.StatusForbidden, "You do not have the Audit Log permission.")
		return false
	}
	return true
}

// filter reads from/to (YYYY-MM-DD, inclusive, server local time or RFC3339),
// category, action, result and search.
func auditFilter(c echo.Context) (repository.AuditFilter, error) {
	f := repository.AuditFilter{
		Category: c.QueryParam("category"),
		Action:   c.QueryParam("action"),
		Result:   c.QueryParam("result"),
		Search:   c.QueryParam("search"),
	}
	parse := func(s string, endOfDay bool) (*time.Time, error) {
		if s == "" {
			return nil, nil
		}
		if t, err := time.Parse(time.RFC3339, s); err == nil {
			return &t, nil
		}
		t, err := time.ParseInLocation("2006-01-02", s, time.Local)
		if err != nil {
			return nil, fmt.Errorf("bad date %q (use YYYY-MM-DD)", s)
		}
		if endOfDay {
			t = t.AddDate(0, 0, 1)
		}
		return &t, nil
	}
	var err error
	if f.From, err = parse(c.QueryParam("from"), false); err != nil {
		return f, err
	}
	if f.To, err = parse(c.QueryParam("to"), true); err != nil {
		return f, err
	}
	return f, nil
}

// List handles GET /api/v1/audit-log.
func (h *AuditHandler) List(c echo.Context) error {
	if !h.allowed(c) {
		return nil
	}
	f, err := auditFilter(c)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, err.Error())
	}
	page, perPage := pageParams(c)
	rows, total, err := h.repo.List(c.Request().Context(), f, page, perPage)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not load the audit log")
	}
	cats, _ := h.repo.Categories(c.Request().Context())
	return c.JSON(http.StatusOK, map[string]interface{}{
		"data": rows, "total": total, "page": page, "perPage": perPage,
		"totalPages": (total + perPage - 1) / perPage, "categories": cats,
	})
}

// maxExportRows caps one CSV export.
const maxExportRows = 50000

// Export handles GET /api/v1/audit-log/export — CSV of the filtered log. The export
// itself is recorded by the audit middleware.
func (h *AuditHandler) Export(c echo.Context) error {
	if !h.allowed(c) {
		return nil
	}
	f, err := auditFilter(c)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, err.Error())
	}
	rows, _, err := h.repo.List(c.Request().Context(), f, 1, maxExportRows)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not export the audit log")
	}
	name := "audit-log-" + time.Now().Format("20060102-150405") + ".csv"
	c.Response().Header().Set(echo.HeaderContentType, "text/csv; charset=utf-8")
	c.Response().Header().Set("Content-Disposition", `attachment; filename="`+name+`"`)
	c.Response().WriteHeader(http.StatusOK)
	w := csv.NewWriter(c.Response())
	_ = w.Write([]string{"Time", "Actor", "Email", "IP", "Category", "Action", "Method", "Path", "Target", "Status", "Result", "Detail", "User agent"})
	for _, r := range rows {
		status := ""
		if r.Status > 0 {
			status = strconv.Itoa(r.Status)
		}
		_ = w.Write([]string{
			r.CreatedAt.Format(time.RFC3339), csvSafe(r.ActorName), csvSafe(r.Email), r.IPAddress, r.Category, r.Action,
			r.Method, csvSafe(r.Path), csvSafe(r.Target), status, r.Result, csvSafe(r.Detail), csvSafe(r.UserAgent),
		})
	}
	w.Flush()
	return w.Error()
}

// csvSafe stops spreadsheet formula injection (a cell starting with = + - @).
func csvSafe(s string) string {
	if s != "" && (s[0] == '=' || s[0] == '+' || s[0] == '-' || s[0] == '@') {
		return "'" + s
	}
	return s
}
