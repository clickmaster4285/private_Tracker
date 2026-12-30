package handlers

import (
	"log"
	"net/http"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

// SetShiftService wires GET /machines/self/shifts to the schedule code behind GET /schedules/me.
func (h *MachineHandler) SetShiftService(s *services.TimeAttendanceService) { h.shifts = s }

// machineShift is one assigned employee's shift. Schedule is exactly the GET /schedules/me
// answer (extra time, extra shifts and replacements included); NoShift = that route's 404.
type machineShift struct {
	EmployeeID string                `json:"employeeId"`
	NoShift    bool                  `json:"noShift"`
	Schedule   *dto.ScheduleResponse `json:"schedule"`
}

// MachineShifts handles GET /api/v1/machines/self/shifts (machine token).
//
// The PC's service stores each employee's shift so the Face Gate can refuse "no shift" /
// "outside shift" before a profile is opened. Until now it could only download a shift with the
// device token of a Windows profile where that employee had signed in before, so an employee
// new to the PC (or any employee after a reinstall) had no stored shift: the gate let them in
// and the tracker signed them out 60 s later. This route gives the PC the shifts of every
// employee assigned to it, using its own token. Only those employees, only shift times.
//
// An employee whose schedule cannot be loaded is left out, so the PC keeps what it has for them.
func (h *MachineHandler) MachineShifts(c echo.Context) error {
	if h.shifts == nil {
		return apiErr(c, http.StatusNotFound, "Shifts are not available on this server")
	}
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)

	rows, err := h.pool.Query(ctx, `
		SELECT DISTINCT a.employee_id
		FROM machine_assignments a
		JOIN employees e ON e.employee_id = a.employee_id AND e.deleted_at IS NULL
		WHERE a.machine_uuid = $1 AND a.status <> 'removed'`, mid)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load the PC's employees")
	}
	var ids []string
	for rows.Next() {
		var id string
		if rows.Scan(&id) == nil && id != "" {
			ids = append(ids, id)
		}
	}
	rows.Close()

	out := make([]machineShift, 0, len(ids))
	for _, id := range ids {
		schedule, err := h.shifts.GetSchedule(ctx, id)
		if err != nil {
			log.Printf("[machine-shifts] schedule for %s on PC %s failed: %v", id, mid, err)
			continue
		}
		if schedule == nil {
			out = append(out, machineShift{EmployeeID: id, NoShift: true})
			continue
		}
		out = append(out, machineShift{EmployeeID: id, Schedule: schedule})
	}
	return c.JSON(http.StatusOK, map[string]any{"shifts": out})
}
