package handlers

import (
	"encoding/json"
	"io"
	"log"
	"net/http"
	"os"
	"strconv"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/filehash"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/google/uuid"
	"github.com/labstack/echo/v4"
)

// ScreenGuardHandler serves the ScreenGuard models to PCs, accepts their events, and exposes
// the admin list / summary / snapshot endpoints.
type ScreenGuardHandler struct {
	svc *services.ScreenGuardService
}

func NewScreenGuardHandler(svc *services.ScreenGuardService) *ScreenGuardHandler {
	return &ScreenGuardHandler{svc: svc}
}

// ListModels handles DeviceAuth GET /screen-guard/models (manifest: name, size, modTime).
func (h *ScreenGuardHandler) ListModels(c echo.Context) error {
	return c.JSON(http.StatusOK, map[string]any{"models": h.svc.Models()})
}

// DownloadModel handles DeviceAuth GET /screen-guard/models/:name (Range-capable).
func (h *ScreenGuardHandler) DownloadModel(c echo.Context) error {
	name := strings.TrimSpace(c.Param("name"))
	path := h.svc.ModelPath(name)
	if path == "" {
		return echo.NewHTTPError(http.StatusNotFound, "screen guard model not available on this API host")
	}
	f, err := os.Open(path)
	if err != nil {
		return echo.NewHTTPError(http.StatusNotFound, "model file missing")
	}
	defer f.Close()
	st, err := f.Stat()
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	c.Response().Header().Set(echo.HeaderContentType, "application/octet-stream")
	c.Response().Header().Set(echo.HeaderContentDisposition, `attachment; filename="`+name+`"`)
	if sum := filehash.SHA256(path); sum != "" {
		c.Response().Header().Set(filehash.Header, sum)
	}
	http.ServeContent(c.Response(), c.Request(), name, st.ModTime(), f)
	return nil
}

type screenGuardUpload struct {
	ID            string          `json:"id"`
	SessionID     string          `json:"sessionId"`
	Event         string          `json:"event"`
	OccurredAt    string          `json:"occurredAt"`
	PersonID      string          `json:"personId"`
	FrontS        *float64        `json:"frontS"`
	PresentTotalS float64         `json:"presentTotalS"`
	AbsentTotalS  float64         `json:"absentTotalS"`
	CaptureProb   *float64        `json:"captureProb"`
	Payload       json.RawMessage `json:"payload"`
}

// Upload handles DeviceAuth multipart POST /screen-guard/events/upload
// (field "event" = JSON, optional file "snapshot" = webcam JPEG, optional file "screen" = desktop
// screenshot JPEG taken with the alert). Idempotent on the event id.
func (h *ScreenGuardHandler) Upload(c echo.Context) error {
	empID, _ := c.Get("employee_id").(string)
	if strings.TrimSpace(empID) == "" {
		return echo.NewHTTPError(http.StatusUnauthorized, "missing employee")
	}
	machineID, _ := c.Get("device_machine_id").(string)

	var in screenGuardUpload
	if err := json.Unmarshal([]byte(c.FormValue("event")), &in); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "event JSON required")
	}
	if _, err := uuid.Parse(in.ID); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "event id must be a UUID")
	}
	if _, err := uuid.Parse(in.SessionID); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "sessionId must be a UUID")
	}
	if !services.ScreenGuardEventTypes[in.Event] {
		return echo.NewHTTPError(http.StatusBadRequest, "unknown event type")
	}
	occurred, err := time.Parse(time.RFC3339Nano, in.OccurredAt)
	if err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "occurredAt must be RFC3339")
	}

	var snapshot []byte
	if fh, err := c.FormFile("snapshot"); err == nil {
		if fh.Size > h.svc.MaxSnapBytes() {
			return echo.NewHTTPError(http.StatusRequestEntityTooLarge, "snapshot too large")
		}
		src, err := fh.Open()
		if err != nil {
			return echo.NewHTTPError(http.StatusBadRequest, "cannot open snapshot")
		}
		snapshot, err = io.ReadAll(io.LimitReader(src, h.svc.MaxSnapBytes()+1))
		src.Close()
		if err != nil {
			return echo.NewHTTPError(http.StatusBadRequest, "cannot read snapshot")
		}
	}

	// Desktop screenshot: best effort — an unreadable / oversized one is dropped, never fails the alert.
	var screen []byte
	if fh, err := c.FormFile("screen"); err == nil && fh.Size <= h.svc.MaxSnapBytes() {
		if src, err := fh.Open(); err == nil {
			screen, _ = io.ReadAll(io.LimitReader(src, h.svc.MaxSnapBytes()+1))
			src.Close()
		}
	}

	// Webcam picture without the detection drawings (evidence copy): best effort, like "screen".
	var clean []byte
	if fh, err := c.FormFile("clean"); err == nil && fh.Size <= h.svc.MaxSnapBytes() {
		if src, err := fh.Open(); err == nil {
			clean, _ = io.ReadAll(io.LimitReader(src, h.svc.MaxSnapBytes()+1))
			src.Close()
		}
	}

	ev := &repository.ScreenGuardEvent{
		ID:            in.ID,
		EmployeeID:    empID,
		MachineID:     machineID,
		SessionID:     in.SessionID,
		EventType:     in.Event,
		PersonID:      truncate(in.PersonID, 32),
		OccurredAt:    occurred.UTC(),
		FrontS:        in.FrontS,
		PresentTotalS: in.PresentTotalS,
		AbsentTotalS:  in.AbsentTotalS,
		CaptureProb:   in.CaptureProb,
		Payload:       in.Payload,
	}
	replay, err := h.svc.Save(c.Request().Context(), ev, snapshot, screen, clean)
	if err != nil {
		msg := err.Error()
		switch {
		case strings.Contains(msg, "another employee"):
			return echo.NewHTTPError(http.StatusForbidden, msg)
		case strings.Contains(msg, "too large"), strings.Contains(msg, "JPEG"):
			return echo.NewHTTPError(http.StatusBadRequest, msg)
		}
		return echo.NewHTTPError(http.StatusInternalServerError, msg)
	}
	return c.JSON(http.StatusOK, map[string]any{"accepted": true, "id": ev.ID, "idempotentReplay": replay})
}

func truncate(s string, n int) string {
	if len(s) > n {
		return s[:n]
	}
	return s
}

func parseScreenGuardFilter(c echo.Context) (repository.ScreenGuardListFilter, error) {
	f := repository.ScreenGuardListFilter{EmployeeID: strings.TrimSpace(c.QueryParam("employeeId"))}
	if raw := strings.TrimSpace(c.QueryParam("type")); raw != "" {
		for _, t := range strings.Split(raw, ",") {
			t = strings.ToUpper(strings.TrimSpace(t))
			if !services.ScreenGuardEventTypes[t] {
				return f, echo.NewHTTPError(http.StatusBadRequest, "unknown type "+t)
			}
			f.EventTypes = append(f.EventTypes, t)
		}
	}
	parse := func(raw string, endOfDay bool) (*time.Time, error) {
		if raw == "" {
			return nil, nil
		}
		if t, err := time.Parse(time.RFC3339, raw); err == nil {
			return &t, nil
		}
		t, err := time.Parse("2006-01-02", raw)
		if err != nil {
			return nil, echo.NewHTTPError(http.StatusBadRequest, "invalid date (use YYYY-MM-DD or RFC3339)")
		}
		if endOfDay {
			t = t.Add(24*time.Hour - time.Nanosecond)
		}
		return &t, nil
	}
	var err error
	if f.From, err = parse(strings.TrimSpace(c.QueryParam("from")), false); err != nil {
		return f, err
	}
	if f.To, err = parse(strings.TrimSpace(c.QueryParam("to")), true); err != nil {
		return f, err
	}
	return f, nil
}

// List handles JWT GET /screen-guard/events (infinite scroll; cursor = "<RFC3339Nano>|<id>").
func (h *ScreenGuardHandler) List(c echo.Context) error {
	f, err := parseScreenGuardFilter(c)
	if err != nil {
		return err
	}
	f.Limit, _ = strconv.Atoi(c.QueryParam("limit"))
	if f.Limit <= 0 || f.Limit > 200 {
		f.Limit = 40
	}
	if raw := strings.TrimSpace(c.QueryParam("cursor")); raw != "" {
		parts := strings.SplitN(raw, "|", 2)
		if t, e := time.Parse(time.RFC3339Nano, parts[0]); e == nil {
			f.Cursor = &t
			if len(parts) == 2 {
				f.CursorID = parts[1]
			}
		}
	}
	items, err := h.svc.List(c.Request().Context(), f)
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	next := ""
	if len(items) > 0 {
		last := items[len(items)-1]
		next = last.OccurredAt.UTC().Format(time.RFC3339Nano) + "|" + last.ID
	}
	return c.JSON(http.StatusOK, map[string]any{"data": items, "nextCursor": next, "hasMore": len(items) >= f.Limit})
}

// Summary handles JWT GET /screen-guard/summary (same filters as List).
func (h *ScreenGuardHandler) Summary(c echo.Context) error {
	f, err := parseScreenGuardFilter(c)
	if err != nil {
		return err
	}
	s, err := h.svc.Summary(c.Request().Context(), f)
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	return c.JSON(http.StatusOK, s)
}

// Snapshot handles JWT GET /screen-guard/events/:id/snapshot (annotated webcam alert JPEG).
func (h *ScreenGuardHandler) Snapshot(c echo.Context) error { return h.serveMedia(c, "snapshot") }

// Clean handles JWT GET /screen-guard/events/:id/clean (the same webcam picture without the
// detection drawings; 404 for alerts from older PCs).
func (h *ScreenGuardHandler) Clean(c echo.Context) error { return h.serveMedia(c, "clean") }

// Screen handles JWT GET /screen-guard/events/:id/screen (desktop screenshot taken with the alert).
func (h *ScreenGuardHandler) Screen(c echo.Context) error { return h.serveMedia(c, "screen") }

func (h *ScreenGuardHandler) serveMedia(c echo.Context, kind string) error {
	id := strings.TrimSpace(c.Param("id"))
	if _, err := uuid.Parse(id); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "invalid id")
	}
	ev, err := h.svc.Get(c.Request().Context(), id)
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	if ev == nil {
		return echo.NewHTTPError(http.StatusNotFound, "no snapshot")
	}
	rel := ev.SnapshotRelPath
	switch kind {
	case "screen":
		rel = ev.ScreenRelPath
	case "clean":
		rel = services.CleanRelPath(ev)
	}
	if rel == "" {
		return echo.NewHTTPError(http.StatusNotFound, "no snapshot")
	}
	abs, err := h.svc.SnapshotPath(rel)
	if err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "invalid path")
	}
	f, err := os.Open(abs)
	if err != nil {
		return echo.NewHTTPError(http.StatusNotFound, "file missing")
	}
	defer f.Close()
	st, err := f.Stat()
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	c.Response().Header().Set(echo.HeaderContentType, "image/jpeg")
	http.ServeContent(c.Response(), c.Request(), st.Name(), st.ModTime(), f)
	return nil
}

// LockStatus handles DeviceAuth GET /screen-guard/lock/:eventId — the PC polls the lock raised by
// its own alert. state: "pending" (alert not uploaded yet), "locked", "unlocked".
func (h *ScreenGuardHandler) LockStatus(c echo.Context) error {
	empID, _ := c.Get("employee_id").(string)
	id := strings.TrimSpace(c.Param("eventId"))
	if _, err := uuid.Parse(id); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "invalid event id")
	}
	l, err := h.svc.GetLockByEvent(c.Request().Context(), id)
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	if l == nil {
		return c.JSON(http.StatusOK, map[string]any{"state": "pending"})
	}
	if l.EmployeeID != empID {
		return echo.NewHTTPError(http.StatusForbidden, "lock belongs to another employee")
	}
	state := "locked"
	if l.UnlockedAt != nil {
		state = "unlocked"
	}
	// Delivery status for the web: the PC asked now; an "unlocked" answer is the delivery.
	if err := h.svc.TouchLockPoll(c.Request().Context(), id); err != nil {
		log.Printf("[screen-guard] lock %s: delivery status not recorded: %v", id, err)
	}
	return c.JSON(http.StatusOK, map[string]any{"state": state, "lockId": l.ID, "unlockedAt": l.UnlockedAt,
		"unlockedBy": l.UnlockedBy, "unlockNote": l.UnlockNote})
}

// LockAck handles DeviceAuth POST /screen-guard/lock/:eventId/ack — the PC removed the lock screen
// after an admin unlock (client 0.0.98+). The web then shows "Unlocked on the PC".
func (h *ScreenGuardHandler) LockAck(c echo.Context) error {
	empID, _ := c.Get("employee_id").(string)
	id := strings.TrimSpace(c.Param("eventId"))
	if _, err := uuid.Parse(id); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "invalid event id")
	}
	ok, err := h.svc.AckLockUnlocked(c.Request().Context(), id, empID)
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	if !ok {
		return echo.NewHTTPError(http.StatusNotFound, "no unlocked lock of yours with this id")
	}
	return c.JSON(http.StatusOK, map[string]any{"ok": true})
}

// ListLocks handles JWT GET /screen-guard/locks?status=active|all&employeeId=&from=&to=&cursor=&limit=
// (status=all = every blocked screen, newest first; cursor = "<RFC3339Nano>|<id>").
func (h *ScreenGuardHandler) ListLocks(c echo.Context) error {
	ef, err := parseScreenGuardFilter(c)
	if err != nil {
		return err
	}
	f := repository.ScreenGuardLockFilter{
		ActiveOnly: strings.TrimSpace(c.QueryParam("status")) != "all",
		EmployeeID: ef.EmployeeID, From: ef.From, To: ef.To,
	}
	f.Limit, _ = strconv.Atoi(c.QueryParam("limit"))
	if f.Limit <= 0 || f.Limit > 200 {
		f.Limit = 50
	}
	if raw := strings.TrimSpace(c.QueryParam("cursor")); raw != "" {
		parts := strings.SplitN(raw, "|", 2)
		if t, e := time.Parse(time.RFC3339Nano, parts[0]); e == nil && len(parts) == 2 {
			if id, e2 := strconv.ParseInt(parts[1], 10, 64); e2 == nil {
				f.Cursor, f.CursorID = &t, id
			}
		}
	}
	items, err := h.svc.ListLocks(c.Request().Context(), f)
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	next := ""
	if len(items) > 0 {
		last := items[len(items)-1]
		next = last.LockedAt.UTC().Format(time.RFC3339Nano) + "|" + strconv.FormatInt(last.ID, 10)
	}
	return c.JSON(http.StatusOK, map[string]any{"data": items, "nextCursor": next, "hasMore": len(items) >= f.Limit})
}

// Unlock handles JWT POST /screen-guard/locks/:id/unlock {note} — only an admin can unlock a PC.
// UnlockAll handles JWT POST /screen-guard/locks/unlock-all {note, employeeId?} — opens every
// still-locked PC at once (each PC sees the unlock on its next 5 s poll).
func (h *ScreenGuardHandler) UnlockAll(c echo.Context) error {
	var body struct {
		Note       string `json:"note"`
		EmployeeID string `json:"employeeId"`
	}
	if err := c.Bind(&body); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "body must be {\"note\": \"...\", \"employeeId\"?: \"...\"}")
	}
	uid, _ := c.Get("user_id").(string)
	n, err := h.svc.UnlockAll(c.Request().Context(), strings.TrimSpace(body.EmployeeID), uid,
		truncate(strings.TrimSpace(body.Note), 500))
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	return c.JSON(http.StatusOK, map[string]any{"unlocked": n})
}

func (h *ScreenGuardHandler) Unlock(c echo.Context) error {
	id, err := strconv.ParseInt(c.Param("id"), 10, 64)
	if err != nil || id <= 0 {
		return echo.NewHTTPError(http.StatusBadRequest, "invalid lock id")
	}
	var body struct {
		Note string `json:"note"`
	}
	// A body that is not {"note": "..."} must fail loudly: it used to be ignored, so a double-encoded
	// body from the web silently stored an empty note and the employee never saw the message.
	if err := c.Bind(&body); err != nil {
		return echo.NewHTTPError(http.StatusBadRequest, "body must be {\"note\": \"...\"}")
	}
	uid, _ := c.Get("user_id").(string)
	ok, err := h.svc.Unlock(c.Request().Context(), id, uid, truncate(strings.TrimSpace(body.Note), 500))
	if err != nil {
		return echo.NewHTTPError(http.StatusInternalServerError, err.Error())
	}
	if !ok {
		return echo.NewHTTPError(http.StatusNotFound, "lock not found")
	}
	return c.JSON(http.StatusOK, map[string]any{"unlocked": true, "id": id})
}
