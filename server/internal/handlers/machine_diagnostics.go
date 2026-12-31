package handlers

// Remote diagnostics (migration 122): the PC uploads the report of a 'collect_diagnostics'
// command over its own machine token. POST /api/v1/machines/self/diagnostics {commandId, report}.

import (
	"net/http"
	"regexp"
	"strings"

	"github.com/labstack/echo/v4"
)

var diagUUIDRe = regexp.MustCompile(`^[0-9a-fA-F-]{36}$`)

const maxDiagnosticsReport = 2 << 20 // 2 MB of text

// UploadDiagnostics handles POST /api/v1/machines/self/diagnostics.
func (h *MachineHandler) UploadDiagnostics(c echo.Context) error {
	mid, _ := c.Get("machineUuid").(string)
	var req struct {
		CommandID string `json:"commandId"`
		Report    string `json:"report"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if req.Report == "" {
		return apiErr(c, http.StatusBadRequest, "Empty report")
	}
	// PostgreSQL TEXT cannot hold a zero byte; Windows tools (certutil, setup logs) write UTF-16
	// files whose bytes show up as \x00 when a script reads them. Drop them instead of a 500.
	req.Report = strings.ToValidUTF8(strings.ReplaceAll(req.Report, "\x00", ""), "?")
	if len(req.Report) > maxDiagnosticsReport {
		req.Report = req.Report[:maxDiagnosticsReport] + "\n…(truncated)"
	}
	var cmdID *string
	if diagUUIDRe.MatchString(req.CommandID) {
		cmdID = &req.CommandID
	}
	if _, err := h.pool.Exec(c.Request().Context(),
		`INSERT INTO machine_diagnostics (machine_uuid, command_id, report) VALUES ($1, $2::uuid, $3)`,
		mid, cmdID, req.Report); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save the report")
	}
	return c.NoContent(http.StatusNoContent)
}
