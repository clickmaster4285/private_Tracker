package handlers

// Face Gate (migration 094).
//
//   PUT /api/v1/machines/:id/face-gate  {enabled}   (JWT)        admin switch per PC
//   GET /api/v1/machines/self/gate-faces            (machine)    face templates of the
//       employees assigned to this PC, so the gate screen can tell umer / sohaib / saqib apart.
//
// The templates leave the server only for employees whose Windows account on THIS PC is ready
// (assignment status created) and who are not deleted.

import (
	"net/http"

	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/labstack/echo/v4"
)

// SetFaceService gives the handler access to decrypted face templates (gate-faces).
func (h *MachineHandler) SetFaceService(fs *services.FaceService) { h.faces = fs }

type gateTemplate struct {
	PoseID string    `json:"poseId"`
	Vector []float32 `json:"vector"`
}

type gateEmployee struct {
	EmployeeID  string         `json:"employeeId"`
	Name        string         `json:"name"`
	WindowsUser string         `json:"windowsUser"`
	Templates   []gateTemplate `json:"templates"`
}

// SetFaceGate handles PUT /api/v1/machines/:id/face-gate.
func (h *MachineHandler) SetFaceGate(c echo.Context) error {
	var req struct {
		Enabled bool `json:"enabled"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	tag, err := h.pool.Exec(c.Request().Context(),
		`UPDATE machines SET face_gate = $2 WHERE id = $1`, c.Param("id"), req.Enabled)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	if tag.RowsAffected() == 0 {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	h.notify(c.Param("id"))
	return c.JSON(http.StatusOK, map[string]bool{"enabled": req.Enabled})
}

// SetSettings handles PUT /api/v1/machines/:id/settings {awayLockSec?, webcamAlwaysOn?}.
func (h *MachineHandler) SetSettings(c echo.Context) error {
	var req struct {
		AwayLockSec    *int  `json:"awayLockSec"`
		WebcamAlwaysOn *bool `json:"webcamAlwaysOn"`
		Seat           *string `json:"seat"`
		Room           *string `json:"room"`
		Floor          *string `json:"floor"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if req.AwayLockSec != nil && (*req.AwayLockSec < 0 || (*req.AwayLockSec > 0 && *req.AwayLockSec < 5) || *req.AwayLockSec > 3600) {
		return apiErr(c, http.StatusBadRequest, "Face presence lock must be 0 (off) or 5 to 3600 seconds")
	}
	tag, err := h.pool.Exec(c.Request().Context(), `
		UPDATE machines SET
			away_lock_sec    = COALESCE($2, away_lock_sec),
			webcam_always_on = COALESCE($3, webcam_always_on),
			seat  = COALESCE(left(btrim($4), 40), seat),
			room  = COALESCE(left(btrim($5), 40), room),
			floor = COALESCE(left(btrim($6), 40), floor)
		WHERE id = $1`, c.Param("id"), req.AwayLockSec, req.WebcamAlwaysOn, req.Seat, req.Room, req.Floor)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	if tag.RowsAffected() == 0 {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	h.notify(c.Param("id"))
	return c.JSON(http.StatusOK, map[string]bool{"ok": true})
}

// GateFaces handles GET /api/v1/machines/self/gate-faces (machine token).
func (h *MachineHandler) GateFaces(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	if h.faces == nil {
		return apiErr(c, http.StatusServiceUnavailable, "Face service not available")
	}
	rows, err := h.pool.Query(ctx, `
		SELECT a.employee_id, e.name, a.windows_user
		FROM machine_assignments a
		JOIN employees e ON e.employee_id = a.employee_id AND e.deleted_at IS NULL
		WHERE a.machine_uuid = $1 AND a.status = 'created'
		ORDER BY lower(e.name)`, mid)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load employees")
	}
	list := []gateEmployee{}
	for rows.Next() {
		var g gateEmployee
		if rows.Scan(&g.EmployeeID, &g.Name, &g.WindowsUser) == nil {
			list = append(list, g)
		}
	}
	rows.Close()

	out := make([]gateEmployee, 0, len(list))
	for _, g := range list {
		_, templates, err := h.faces.ListMyEmbeddingTemplates(ctx, g.EmployeeID)
		if err != nil || len(templates) == 0 {
			continue // no face enrolled → cannot open by face
		}
		g.Templates = make([]gateTemplate, 0, len(templates))
		for _, t := range templates {
			if len(t.Vector) == 0 {
				continue
			}
			g.Templates = append(g.Templates, gateTemplate{PoseID: t.PoseID, Vector: t.Vector})
		}
		if len(g.Templates) > 0 {
			out = append(out, g)
		}
	}
	return c.JSON(http.StatusOK, map[string]any{"employees": out})
}
