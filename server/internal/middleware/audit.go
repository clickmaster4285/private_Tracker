package middleware

import (
	"context"
	"log"
	"net/http"
	"regexp"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/clientip"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/labstack/echo/v4"
)

// AuditTrail records every console (admin JWT) action into audit_log.
//
// Register it with e.Use: it runs around the route's own middleware, so by the time
// the handler returns JWTAuth has put user_id on the context. Requests without a
// console user (devices, workers, public downloads) are skipped, and so are reads,
// except reads that hand out data (exports, downloads, keys).
//
// Writes go through a buffered queue so a slow database never slows the console;
// if the queue is full the entry is dropped and logged to stderr.
func AuditTrail(repo *repository.AuditRepo, ips *clientip.Resolver) echo.MiddlewareFunc {
	queue := make(chan repository.AuditEntry, 2048)
	go func() {
		for e := range queue {
			ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
			if err := repo.Insert(ctx, e); err != nil {
				log.Printf("[audit] write failed (%s %s): %v", e.Method, e.Path, err)
			}
			cancel()
		}
	}()

	return func(next echo.HandlerFunc) echo.HandlerFunc {
		return func(c echo.Context) error {
			start := time.Now()
			err := next(c)

			req := c.Request()
			route := c.Path()
			if !shouldAudit(req.Method, route) {
				return err
			}
			userID, _ := c.Get("user_id").(string)
			if !uuidRe.MatchString(userID) {
				return err // not a console user
			}
			if _, isDevice := c.Get("device_id").(string); isDevice {
				return err
			}

			status := c.Response().Status
			if err != nil {
				if he, ok := err.(*echo.HTTPError); ok {
					status = he.Code
				} else if status < 400 {
					status = http.StatusInternalServerError
				}
			}
			result := "success"
			if status >= 400 {
				result = "failure"
			}
			sessionID, _ := c.Get("session_id").(string)
			ip := ""
			if ips != nil {
				if a := ips.FromRequest(req); a.IsValid() {
					ip = a.String()
				}
			}
			if ip == "" {
				ip = c.RealIP()
			}

			entry := repository.AuditEntry{
				UserID:    userID,
				SessionID: sessionID,
				IP:        ip,
				UserAgent: truncateAudit(req.UserAgent(), 300),
				Category:  auditCategory(route),
				Action:    auditAction(req.Method, route),
				Method:    req.Method,
				Route:     route,
				Path:      truncateAudit(req.URL.Path, 500),
				Target:    truncateAudit(auditTarget(c), 500),
				Status:    status,
				Result:    result,
				LatencyMS: int(time.Since(start).Milliseconds()),
			}
			select {
			case queue <- entry:
			default:
				log.Printf("[audit] queue full, dropped %s %s by %s", entry.Method, entry.Path, userID)
			}
			return err
		}
	}
}

var uuidRe = regexp.MustCompile(`^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$`)

// High-frequency calls that are not admin decisions (keep-alives, socket tickets).
var auditSkipSuffixes = []string{"/heartbeat", "/auth/activity", "/auth/refresh", "-ticket", "/ticket"}

// Reads that hand data out of the system.
var auditSensitiveRead = []string{"/export", "/download", "/keys", "/reveal", "/credentials", "/recovery-codes", ".csv"}

func shouldAudit(method, route string) bool {
	if route == "" || !strings.HasPrefix(route, "/api/v1/") {
		return false
	}
	for _, s := range auditSkipSuffixes {
		if strings.HasSuffix(route, s) {
			return false
		}
	}
	switch method {
	case http.MethodPost, http.MethodPut, http.MethodPatch, http.MethodDelete:
		return true
	case http.MethodGet:
		r := strings.ToLower(route)
		for _, s := range auditSensitiveRead {
			if strings.Contains(r, s) {
				return true
			}
		}
	}
	return false
}

// auditCategory is the first path segment after /api/v1, e.g. "machines".
func auditCategory(route string) string {
	rest := strings.TrimPrefix(route, "/api/v1/")
	if i := strings.IndexByte(rest, '/'); i >= 0 {
		rest = rest[:i]
	}
	return rest
}

// auditAction names what kind of change the call was.
func auditAction(method, route string) string {
	r := strings.ToLower(route)
	last := r[strings.LastIndexByte(r, '/')+1:]
	switch {
	case strings.HasSuffix(r, "/auth/logout"):
		return "logout"
	case strings.Contains(r, "/export") || strings.HasSuffix(r, ".csv"):
		return "export"
	case strings.Contains(r, "/download"):
		return "download"
	case method == http.MethodGet:
		return "view"
	case method == http.MethodDelete:
		return "delete"
	case method == http.MethodPut || method == http.MethodPatch:
		return "update"
	case strings.HasPrefix(last, ":") || last == "":
		return "create"
	}
	// POST /machines/:id/unlock → "unlock", POST /employees → "create"
	parts := strings.Split(strings.Trim(r, "/"), "/")
	if len(parts) >= 2 && strings.HasPrefix(parts[len(parts)-2], ":") {
		return last
	}
	if len(parts) == 3 { // /api/v1/<collection>
		return "create"
	}
	return last
}

// auditTarget lists the route parameters, e.g. "id=42".
func auditTarget(c echo.Context) string {
	names := c.ParamNames()
	if len(names) == 0 {
		return ""
	}
	vals := c.ParamValues()
	parts := make([]string, 0, len(names))
	for i, n := range names {
		if i < len(vals) {
			parts = append(parts, n+"="+vals[i])
		}
	}
	return strings.Join(parts, " ")
}

func truncateAudit(s string, n int) string {
	if len(s) <= n {
		return s
	}
	return s[:n]
}
