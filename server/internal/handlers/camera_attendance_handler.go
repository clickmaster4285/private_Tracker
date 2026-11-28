package handlers

import (
	"crypto/subtle"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"os"
	"strconv"
	"strings"

	"github.com/labstack/echo/v4"

	"github.com/alpha-ai-tracker/server/internal/services"
)

// CameraAttendanceHandler serves three audiences:
//   - camera_worker (X-Camera-Worker-Key): config, templates, detections, heartbeat
//   - the employee PC (DeviceAuth): GET /camera-attendance/me/gate
//   - the web admin (JWT + RBAC camera-attendance): day list, detections, summary, snapshot
type CameraAttendanceHandler struct {
	svc       *services.CameraAttendanceService
	access    *services.AccessChecker
	workerKey string
}

func NewCameraAttendanceHandler(svc *services.CameraAttendanceService, access *services.AccessChecker, workerKey string) *CameraAttendanceHandler {
	return &CameraAttendanceHandler{svc: svc, access: access, workerKey: strings.TrimSpace(workerKey)}
}

func (h *CameraAttendanceHandler) authorizeWorker(c echo.Context) error {
	if h.workerKey == "" {
		return echo.NewHTTPError(http.StatusServiceUnavailable, "CAMERA_WORKER_API_KEY is not set on the API host")
	}
	got := strings.TrimSpace(c.Request().Header.Get("X-Camera-Worker-Key"))
	if got == "" || subtle.ConstantTimeCompare([]byte(got), []byte(h.workerKey)) != 1 {
		return echo.NewHTTPError(http.StatusUnauthorized, "camera worker auth required")
	}
	return nil
}

func (h *CameraAttendanceHandler) authorizeAdmin(c echo.Context) error {
	userID, _ := c.Get("user_id").(string)
	if userID == "" {
		return echo.NewHTTPError(http.StatusUnauthorized, "authentication required")
	}
	_, _, ok, err := h.access.Check(c.Request().Context(), userID, services.CameraAttendancePermission)
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	if !ok {
		return echo.NewHTTPError(http.StatusForbidden, "you do not have access to Camera Attendance")
	}
	return nil
}

func mapCameraErr(err error) error {
	switch {
	case errors.Is(err, services.ErrCameraAttendanceInvalid):
		return echo.NewHTTPError(http.StatusBadRequest, err.Error())
	case errors.Is(err, services.ErrCameraAttendanceNotFound):
		return echo.NewHTTPError(http.StatusNotFound, "not found")
	default:
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
}

// ── worker ───────────────────────────────────────────────────────────────

// WorkerConfig GET /internal/camera-worker/config
func (h *CameraAttendanceHandler) WorkerConfig(c echo.Context) error {
	if err := h.authorizeWorker(c); err != nil {
		return err
	}
	cfg, err := h.svc.WorkerConfig(c.Request().Context())
	if err != nil {
		return mapCameraErr(err)
	}
	return c.JSON(http.StatusOK, cfg)
}

// WorkerTemplates GET /internal/camera-worker/templates (If-None-Match: <fingerprint> → 304)
func (h *CameraAttendanceHandler) WorkerTemplates(c echo.Context) error {
	if err := h.authorizeWorker(c); err != nil {
		return err
	}
	fp, list, err := h.svc.Templates(c.Request().Context())
	if err != nil {
		return mapCameraErr(err)
	}
	etag := `"` + fp + `"`
	if inm := strings.TrimSpace(c.Request().Header.Get("If-None-Match")); inm != "" && (inm == etag || inm == fp) {
		return c.NoContent(http.StatusNotModified)
	}
	c.Response().Header().Set("ETag", etag)
	return c.JSON(http.StatusOK, map[string]any{"fingerprint": fp, "templates": list})
}

// WorkerHeartbeat POST /internal/camera-worker/heartbeat
func (h *CameraAttendanceHandler) WorkerHeartbeat(c echo.Context) error {
	if err := h.authorizeWorker(c); err != nil {
		return err
	}
	var hb services.CameraWorkerHeartbeat
	if err := c.Bind(&hb); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "invalid heartbeat body")
	}
	h.svc.RecordHeartbeat(hb)
	return c.JSON(http.StatusOK, map[string]any{"ok": true})
}

// WorkerDetection POST /internal/camera-worker/detections
// multipart: field "detection" = JSON, optional file "snapshot" = JPEG.
func (h *CameraAttendanceHandler) WorkerDetection(c echo.Context) error {
	if err := h.authorizeWorker(c); err != nil {
		return err
	}
	var in services.CameraDetectionInput
	if raw := c.FormValue("detection"); raw != "" {
		if err := json.Unmarshal([]byte(raw), &in); err != nil {
			return echo.NewHTTPError(http.StatusBadRequest, "detection JSON invalid")
		}
	} else if err := c.Bind(&in); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "detection JSON required")
	}
	var snap []byte
	if fh, err := c.FormFile("snapshot"); err == nil {
		f, err := fh.Open()
		if err == nil {
			snap, _ = io.ReadAll(io.LimitReader(f, 4<<20))
			_ = f.Close()
		}
	}
	res, err := h.svc.RecordDetection(c.Request().Context(), in, snap)
	if err != nil {
		return mapCameraErr(err)
	}
	return c.JSON(http.StatusOK, res)
}

// ── PC (DeviceAuth) ──────────────────────────────────────────────────────

// MyGate GET /camera-attendance/me/gate — may this PC use the internet now?
func (h *CameraAttendanceHandler) MyGate(c echo.Context) error {
	empID, _ := c.Get("employee_id").(string)
	if strings.TrimSpace(empID) == "" {
		return echo.NewHTTPError(http.StatusUnauthorized, "missing employee")
	}
	st, err := h.svc.Gate(c.Request().Context(), empID)
	if err != nil {
		return mapCameraErr(err)
	}
	return c.JSON(http.StatusOK, st)
}

// ── admin (JWT) ──────────────────────────────────────────────────────────

func camAtoi(s string, def int) int {
	if n, err := strconv.Atoi(strings.TrimSpace(s)); err == nil {
		return n
	}
	return def
}

// ListDay GET /camera-attendance?date=&search=&status=&page=&perPage=
func (h *CameraAttendanceHandler) ListDay(c echo.Context) error {
	if err := h.authorizeAdmin(c); err != nil {
		return err
	}
	res, err := h.svc.ListDay(c.Request().Context(), c.QueryParam("date"), c.QueryParam("search"),
		c.QueryParam("status"), camAtoi(c.QueryParam("page"), 1), camAtoi(c.QueryParam("perPage"), 30))
	if err != nil {
		return mapCameraErr(err)
	}
	return c.JSON(http.StatusOK, res)
}

// ListEvents GET /camera-attendance/events?employeeId=&date=&cameraId=&page=&perPage=
func (h *CameraAttendanceHandler) ListEvents(c echo.Context) error {
	if err := h.authorizeAdmin(c); err != nil {
		return err
	}
	camID, _ := strconv.ParseInt(c.QueryParam("cameraId"), 10, 64)
	res, err := h.svc.ListEvents(c.Request().Context(), c.QueryParam("employeeId"), c.QueryParam("date"), camID,
		camAtoi(c.QueryParam("page"), 1), camAtoi(c.QueryParam("perPage"), 30))
	if err != nil {
		return mapCameraErr(err)
	}
	return c.JSON(http.StatusOK, res)
}

// Summary GET /camera-attendance/summary?date=
func (h *CameraAttendanceHandler) Summary(c echo.Context) error {
	if err := h.authorizeAdmin(c); err != nil {
		return err
	}
	res, err := h.svc.Summary(c.Request().Context(), c.QueryParam("date"))
	if err != nil {
		return mapCameraErr(err)
	}
	return c.JSON(http.StatusOK, res)
}

// Snapshot GET /camera-attendance/events/:id/snapshot
func (h *CameraAttendanceHandler) Snapshot(c echo.Context) error {
	if err := h.authorizeAdmin(c); err != nil {
		return err
	}
	abs, err := h.svc.SnapshotPath(c.Request().Context(), c.Param("id"))
	if err != nil {
		return mapCameraErr(err)
	}
	f, err := os.Open(abs)
	if err != nil {
		return echo.NewHTTPError(http.StatusNotFound, "snapshot file missing")
	}
	defer f.Close()
	st, err := f.Stat()
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	c.Response().Header().Set(echo.HeaderContentType, "image/jpeg")
	c.Response().Header().Set("Cache-Control", "private, max-age=86400")
	http.ServeContent(c.Response(), c.Request(), "snapshot.jpg", st.ModTime(), f)
	return nil
}
