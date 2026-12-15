package handlers

// Two-person approval for Remote Tracker Removal.
//
//	POST /api/v1/machines/:id/uninstall              → open a removal request (first admin)
//	GET  /api/v1/machines/removal-requests?status=   → list requests (pending by default)
//	POST /api/v1/machines/removal-requests/:reqId/approve → a DIFFERENT admin approves → uninstall
//	POST /api/v1/machines/removal-requests/:reqId/reject
//	POST /api/v1/machines/removal-requests/:reqId/cancel  → the requester withdraws it

import (
	"net/http"
	"strings"
	"time"

	"github.com/labstack/echo/v4"
)

type removalRequestRow struct {
	ID              string     `json:"id"`
	MachineUUID     string     `json:"machineUuid"`
	Hostname        string     `json:"hostname"`
	RequestedBy     string     `json:"requestedBy"`
	RequestedByName string     `json:"requestedByName"`
	Reason          string     `json:"reason"`
	Status          string     `json:"status"`
	DecidedBy       string     `json:"decidedBy"`
	DecidedByName   string     `json:"decidedByName"`
	DecidedAt       *time.Time `json:"decidedAt,omitempty"`
	CreatedAt       time.Time  `json:"createdAt"`
	// True when the signed-in admin is the one who requested it (can't approve their own).
	Mine bool `json:"mine"`
}

func (h *MachineHandler) requireAdmin(c echo.Context) (string, error) {
	ctx := c.Request().Context()
	userID, _ := c.Get("user_id").(string)
	if h.access == nil {
		return "", apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	_, isAdmin, _, err := h.access.Check(ctx, userID)
	if err != nil {
		return "", apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !isAdmin {
		return "", apiErr(c, http.StatusForbidden, "Only the company admin can act on tracker removal")
	}
	return userID, nil
}

// RemovalRequests lists removal requests (pending by default).
func (h *MachineHandler) RemovalRequests(c echo.Context) error {
	me, err := h.requireAdmin(c)
	if err != nil {
		return err
	}
	status := strings.TrimSpace(c.QueryParam("status"))
	if status == "" {
		status = "pending"
	}
	ctx := c.Request().Context()
	var rows pgxRows
	var qErr error
	if status == "all" {
		rows, qErr = h.pool.Query(ctx, `SELECT r.id::text, r.machine_uuid::text, COALESCE(m.hostname,''),
			r.requested_by, r.requested_by_name, r.reason, r.status, r.decided_by, r.decided_by_name, r.decided_at, r.created_at
			FROM machine_removal_requests r JOIN machines m ON m.id = r.machine_uuid
			ORDER BY r.created_at DESC LIMIT 200`)
	} else {
		rows, qErr = h.pool.Query(ctx, `SELECT r.id::text, r.machine_uuid::text, COALESCE(m.hostname,''),
			r.requested_by, r.requested_by_name, r.reason, r.status, r.decided_by, r.decided_by_name, r.decided_at, r.created_at
			FROM machine_removal_requests r JOIN machines m ON m.id = r.machine_uuid
			WHERE r.status = $1 ORDER BY r.created_at DESC LIMIT 200`, status)
	}
	if qErr != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not read removal requests")
	}
	defer rows.Close()
	out := []removalRequestRow{}
	for rows.Next() {
		var r removalRequestRow
		if err := rows.Scan(&r.ID, &r.MachineUUID, &r.Hostname, &r.RequestedBy, &r.RequestedByName,
			&r.Reason, &r.Status, &r.DecidedBy, &r.DecidedByName, &r.DecidedAt, &r.CreatedAt); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Could not read removal requests")
		}
		r.Mine = r.RequestedBy == me
		out = append(out, r)
	}
	return c.JSON(http.StatusOK, map[string]any{"requests": out})
}

// ApproveRemoval: a SECOND administrator approves → the uninstall is queued to the PC.
func (h *MachineHandler) ApproveRemoval(c echo.Context) error {
	me, err := h.requireAdmin(c)
	if err != nil {
		return err
	}
	ctx := c.Request().Context()
	reqID := c.Param("reqId")

	var machineUUID, requestedBy, status string
	if err := h.pool.QueryRow(ctx, `SELECT machine_uuid::text, requested_by, status
		FROM machine_removal_requests WHERE id = $1`, reqID).Scan(&machineUUID, &requestedBy, &status); err != nil {
		return apiErr(c, http.StatusNotFound, "Removal request not found")
	}
	if status != "pending" {
		return apiErr(c, http.StatusConflict, "This request is already "+status)
	}
	if requestedBy == me {
		return apiErr(c, http.StatusForbidden, "A removal must be approved by a DIFFERENT administrator than the one who requested it.")
	}

	// Mark approved, then queue the uninstall (the real removal).
	tag, err := h.pool.Exec(ctx, `UPDATE machine_removal_requests
		SET status='approved', decided_by=$2, decided_by_name=$3, decided_at=NOW()
		WHERE id=$1 AND status='pending'`, reqID, me, h.userName(ctx, me))
	if err != nil || tag.RowsAffected() == 0 {
		return apiErr(c, http.StatusConflict, "The request changed before you approved it; reload and try again.")
	}
	var pending bool
	_ = h.pool.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machine_commands
		WHERE machine_uuid=$1 AND kind='uninstall' AND status IN ('pending','sent'))`, machineUUID).Scan(&pending)
	if !pending {
		if _, err := h.pool.Exec(ctx, `INSERT INTO machine_commands (machine_uuid, kind, target_user)
			VALUES ($1, 'uninstall', '')`, machineUUID); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Approved, but failed to queue the removal: "+err.Error())
		}
		h.notify(machineUUID)
	}
	return c.JSON(http.StatusOK, map[string]string{"status": "approved"})
}

// RejectRemoval / CancelRemoval close a pending request without removing anything.
func (h *MachineHandler) RejectRemoval(c echo.Context) error { return h.closeRequest(c, "rejected") }
func (h *MachineHandler) CancelRemoval(c echo.Context) error { return h.closeRequest(c, "cancelled") }

func (h *MachineHandler) closeRequest(c echo.Context, newStatus string) error {
	me, err := h.requireAdmin(c)
	if err != nil {
		return err
	}
	ctx := c.Request().Context()
	reqID := c.Param("reqId")
	var requestedBy, status string
	if err := h.pool.QueryRow(ctx, `SELECT requested_by, status FROM machine_removal_requests WHERE id=$1`, reqID).
		Scan(&requestedBy, &status); err != nil {
		return apiErr(c, http.StatusNotFound, "Removal request not found")
	}
	if status != "pending" {
		return apiErr(c, http.StatusConflict, "This request is already "+status)
	}
	// A requester may cancel their own; anyone (a second admin) may reject.
	if newStatus == "cancelled" && requestedBy != me {
		return apiErr(c, http.StatusForbidden, "Only the administrator who requested it can cancel it.")
	}
	if _, err := h.pool.Exec(ctx, `UPDATE machine_removal_requests
		SET status=$2, decided_by=$3, decided_by_name=$4, decided_at=NOW() WHERE id=$1 AND status='pending'`,
		reqID, newStatus, me, h.userName(ctx, me)); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not update the request")
	}
	return c.JSON(http.StatusOK, map[string]string{"status": newStatus})
}

// pgxRows is the minimal row interface both query paths return.
type pgxRows interface {
	Next() bool
	Scan(dest ...any) error
	Close()
}
