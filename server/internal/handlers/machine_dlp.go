package handlers

// DLP policy for a PC, authenticated with the PC's OWN machine token (not an employee login).
//
//   GET  /api/v1/machines/self/dlp/policy?sinceVersion=&sinceHash=   (machine)
//   POST /api/v1/machines/self/dlp/policy/ack                        (machine)
//
// Why: the DLP service used to pull with the signed-in employee's device token, read from a
// file the tracker writes. On a shared PC (several employees, Face Gate, employees removed)
// that token was often missing, so the PC stopped receiving policies for good. The machine
// token exists from install on and never depends on who is signed in.
//
// The employee at the screen (if any) is still resolved, so per-employee / per-PC rule sets
// and scoped device control apply exactly as with the old employee-token pull.

import (
	"context"
	"net/http"
	"strconv"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/google/uuid"
	"github.com/labstack/echo/v4"
)

// SetDlpService enables the machine-token DLP policy endpoints.
func (h *MachineHandler) SetDlpService(s *services.DlpService) { h.dlp = s }

// DlpPolicy handles GET /api/v1/machines/self/dlp/policy (machine token).
func (h *MachineHandler) DlpPolicy(c echo.Context) error {
	if h.dlp == nil {
		return apiErr(c, http.StatusServiceUnavailable, "DLP policy service not available")
	}
	since := int64(0)
	if v := c.QueryParam("sinceVersion"); v != "" {
		n, err := strconv.ParseInt(v, 10, 64)
		if err != nil {
			return apiErr(c, http.StatusBadRequest, "Invalid sinceVersion")
		}
		since = n
	}
	ctx := c.Request().Context()
	employeeID, deviceMachineID, _ := h.currentDevice(ctx, c.Get("machineUuid").(string))
	resp, err := h.dlp.PullPolicy(ctx, since, employeeID, deviceMachineID)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to pull DLP policy")
	}
	// Same as the employee-token pull: a rule set can change the bundle without a new version.
	if sinceHash := c.QueryParam("sinceHash"); resp.Unchanged && sinceHash != "" && resp.Hash != "" && sinceHash != resp.Hash {
		resp.Unchanged = false
	}
	return c.JSON(http.StatusOK, resp)
}

// DlpPolicyAck handles POST /api/v1/machines/self/dlp/policy/ack (machine token).
func (h *MachineHandler) DlpPolicyAck(c echo.Context) error {
	if h.dlp == nil {
		return apiErr(c, http.StatusServiceUnavailable, "DLP policy service not available")
	}
	var req dto.DlpPolicyAckRequest
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	ctx := c.Request().Context()
	employeeID, deviceMachineID, regMachineID := h.currentDevice(ctx, c.Get("machineUuid").(string))
	ackMachine := deviceMachineID
	if ackMachine == "" {
		ackMachine = regMachineID // nobody signed in: record it against the PC itself
	}
	resp, err := h.dlp.AckPolicy(ctx, ackMachine, employeeID, req)
	if err != nil {
		msg := err.Error()
		if strings.Contains(msg, "must") || strings.Contains(msg, "required") || strings.Contains(msg, "unknown") {
			return apiErr(c, http.StatusBadRequest, msg)
		}
		return apiErr(c, http.StatusInternalServerError, "Failed to acknowledge policy")
	}
	return c.JSON(http.StatusOK, resp)
}

// SecurityAlert handles POST /api/v1/machines/self/alerts (machine token): a security event the
// PC raised itself (camera turned off, phone pointed at the screen, …). Stored as a DLP alert so
// it shows under Security & DLP → DLP Alerts. The PC has already locked the screen.
func (h *MachineHandler) SecurityAlert(c echo.Context) error {
	var req struct {
		Type       string     `json:"type"`
		Severity   string     `json:"severity"`
		EmployeeID string     `json:"employeeId"`
		Detail     string     `json:"detail"`
		OccurredAt *time.Time `json:"occurredAt"`
		Action     string     `json:"action"`
		// Optional: the PC's own id for this alert (USB plug-in: the ScreenGuard event with the
		// pictures has the same id, so both become one alert).
		ID string `json:"id"`
	}
	if err := c.Bind(&req); err != nil || strings.TrimSpace(req.Type) == "" {
		return apiErr(c, http.StatusBadRequest, "type is required")
	}
	sev := strings.ToLower(strings.TrimSpace(req.Severity))
	if sev != "critical" && sev != "high" && sev != "medium" && sev != "low" {
		sev = "high"
	}
	at := time.Now()
	if req.OccurredAt != nil && !req.OccurredAt.IsZero() && req.OccurredAt.Before(time.Now().Add(5*time.Minute)) {
		at = *req.OccurredAt
	}
	action := strings.ToLower(strings.TrimSpace(req.Action))
	if action != "alerted" && action != "blocked_failed" {
		action = "blocked"
	}
	ctx := c.Request().Context()
	screenEmp, deviceMachineID, regMachineID := h.currentDevice(ctx, c.Get("machineUuid").(string))
	emp := strings.TrimSpace(req.EmployeeID)
	if emp == "" {
		emp = screenEmp
	}
	machineID := deviceMachineID
	if machineID == "" {
		machineID = regMachineID
	}
	id := strings.TrimSpace(req.ID)
	if _, err := uuid.Parse(id); err != nil {
		id = uuid.NewString()
	}
	_, err := h.pool.Exec(ctx, `
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		VALUES ($8::uuid, $1, $2, $3, $4, $7, $5, 'open', $6)
		ON CONFLICT (id) DO NOTHING`,
		clip(emp, 50), machineID, clip(strings.TrimSpace(req.Type), 64), sev, at, clip(req.Detail, 1000), action, id)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save alert")
	}
	return c.JSON(http.StatusOK, map[string]any{"ok": true, "id": id})
}

// currentDevice: the employee at this PC's screen (their Windows account, from the PC's last
// status report), that employee's tracker device id on this PC, and the PC's own registration
// id. Empty employee / device when nobody is signed in.
func (h *MachineHandler) currentDevice(ctx context.Context, mid string) (employeeID, deviceMachineID, regMachineID string) {
	_ = h.pool.QueryRow(ctx, `SELECT machine_id FROM machines WHERE id = $1`, mid).Scan(&regMachineID)
	_ = h.pool.QueryRow(ctx, `
		SELECT a.employee_id,
		       COALESCE((SELECT d.machine_id FROM employee_devices d
		                 WHERE d.employee_id = a.employee_id AND d.revoked_at IS NULL
		                   AND lower(d.device_name) = lower(m.hostname)
		                 ORDER BY d.last_seen_at DESC LIMIT 1), '')
		FROM machines m
		JOIN machine_assignments a ON a.machine_uuid = m.id AND a.status IN ('created', 'pending')
		WHERE m.id = $1
		  AND lower(a.windows_user) = lower(COALESCE(m.pc_status->>'userAtScreen', ''))
		LIMIT 1`, mid).Scan(&employeeID, &deviceMachineID)
	return employeeID, deviceMachineID, regMachineID
}
