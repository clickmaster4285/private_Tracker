package handlers

import (
	"crypto/hmac"
	"crypto/sha256"
	"encoding/binary"
	"errors"
	"fmt"
	"net/http"
	"strings"
	"time"

	"github.com/google/uuid"
	"github.com/jackc/pgx/v5"
	"github.com/labstack/echo/v4"
)

// Offline unlock (migration 135). A locked PC with no network shows a request code; the web turns it
// into an answer code the employee types on the PC. Both sides calculate from the same secret: the
// SHA-256 of the PC's machine token (the server stores exactly that; the PC's service holds the token
// in a file only SYSTEM / administrators can read). Nothing new has to reach the PC, so it works on a
// PC that is offline right now. The same arithmetic lives in client/DlpService/OfflineUnlock.cs.
//
//	request code = 6 random digits + 2 check digits (wrong PC chosen / typing mistake is noticed)
//	answer code  = 6 digits

const (
	offlineUnlockNote  = "Unlocked with a phone code (the PC had no network)."
	offlineUnlockLabel = "alpha-offline-unlock-v1"
)

func offlineUnlockDigits(tokenHash, purpose, text string, mod uint32, width int) string {
	k := hmac.New(sha256.New, []byte(strings.ToLower(strings.TrimSpace(tokenHash))))
	k.Write([]byte(offlineUnlockLabel))
	m := hmac.New(sha256.New, k.Sum(nil))
	m.Write([]byte(purpose + "|" + text))
	return fmt.Sprintf("%0*d", width, binary.BigEndian.Uint32(m.Sum(nil)[:4])%mod)
}

// OfflineUnlockCheck: the 2 check digits that follow the 6 random digits of a request code.
func OfflineUnlockCheck(tokenHash, six string) string {
	return offlineUnlockDigits(tokenHash, "req", six, 100, 2)
}

// OfflineUnlockAnswer: the 6-digit answer for a full 8-digit request code.
func OfflineUnlockAnswer(tokenHash, request string) string {
	return offlineUnlockDigits(tokenHash, "ans", request, 1000000, 6)
}

func digitsOnly(s string) string {
	var b strings.Builder
	for _, r := range s {
		if r >= '0' && r <= '9' {
			b.WriteRune(r)
		}
	}
	return b.String()
}

// IssueOfflineUnlockCode handles JWT POST /api/v1/machines/:id/offline-unlock-code {requestCode, lockId?}
// (company admin only). Returns the answer code; recorded with the admin's name.
func (h *MachineHandler) IssueOfflineUnlockCode(c echo.Context) error {
	ctx := c.Request().Context()
	if h.access == nil {
		return apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	userID, _ := c.Get("user_id").(string)
	u, isAdmin, _, err := h.access.Check(ctx, userID)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !isAdmin {
		return apiErr(c, http.StatusForbidden, "Only the company admin can give an unlock code")
	}
	mid := strings.TrimSpace(c.Param("id"))
	if _, err := uuid.Parse(mid); err != nil {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	var req struct {
		RequestCode string `json:"requestCode"`
		LockID      *int64 `json:"lockId"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	code := digitsOnly(req.RequestCode)
	if len(code) != 8 {
		return apiErr(c, http.StatusBadRequest, "The code on the lock screen has 8 digits")
	}
	var tokenHash, host, regID string
	err = h.pool.QueryRow(ctx, `SELECT token_hash, hostname, machine_id FROM machines WHERE id = $1`, mid).
		Scan(&tokenHash, &host, &regID)
	if errors.Is(err, pgx.ErrNoRows) {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load the PC")
	}
	if strings.TrimSpace(tokenHash) == "" {
		return apiErr(c, http.StatusConflict, "This PC is not registered with this server, so it cannot check a code")
	}
	if OfflineUnlockCheck(tokenHash, code[:6]) != code[6:] {
		return apiErr(c, http.StatusUnprocessableEntity,
			"This code is not from "+gateOtpHost(host)+". Check that you chose the right PC and that every digit is right.")
	}
	by := "an administrator"
	if u != nil {
		if n := strings.TrimSpace(u.Name); n != "" {
			by = n
		} else if e := strings.TrimSpace(u.Email); e != "" {
			by = e
		}
	}
	var lockID *int64
	emp := ""
	if req.LockID != nil {
		var e string
		if h.pool.QueryRow(ctx, `SELECT employee_id FROM screen_guard_locks WHERE id = $1`, *req.LockID).Scan(&e) == nil {
			lockID, emp = req.LockID, e
		}
	}
	if emp == "" {
		emp, _, _ = h.currentDevice(ctx, mid)
	}
	tx, err := h.pool.Begin(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	defer tx.Rollback(ctx) // no-op after Commit
	if _, err := tx.Exec(ctx, `
		INSERT INTO offline_unlock_codes (machine_uuid, request_code, issued_by, issued_by_name, lock_id)
		VALUES ($1, $2, $3, $4, $5)`, mid, code, userID, clip(by, 200), lockID); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	note := fmt.Sprintf("Unlock code for a PC with no network given by %s for %s. It opens that one lock only.", by, gateOtpHost(host))
	if _, err := tx.Exec(ctx, `
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		VALUES (gen_random_uuid(), $1, $2, 'offline_unlock_issued', 'low', 'alerted', NOW(), 'resolved', $3)`,
		clip(emp, 50), regID, clip(note, 1000)); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to record the change: "+err.Error())
	}
	if err := tx.Commit(ctx); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	a := OfflineUnlockAnswer(tokenHash, code)
	return c.JSON(http.StatusOK, map[string]any{
		"answer":      a[:3] + " " + a[3:],
		"pcName":      gateOtpHost(host),
		"requestCode": code[:4] + "-" + code[4:],
	})
}

// OfflineUnlockUsed handles machine-token POST /api/v1/machines/self/offline-unlock-used
// {requestCode, eventId, usedAt}: the PC's service accepted an answer code while offline and reports
// it once the network is back. The lock is then shown as unlocked on the web, with the real time.
func (h *MachineHandler) OfflineUnlockUsed(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	var req struct {
		RequestCode string     `json:"requestCode"`
		EventID     string     `json:"eventId"`
		UsedAt      *time.Time `json:"usedAt"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	code := digitsOnly(req.RequestCode)
	if len(code) != 8 {
		return apiErr(c, http.StatusBadRequest, "requestCode must have 8 digits")
	}
	usedAt := time.Now()
	if req.UsedAt != nil && !req.UsedAt.IsZero() && req.UsedAt.Before(time.Now().Add(5*time.Minute)) {
		usedAt = *req.UsedAt
	}
	var eventID *string
	if id := strings.TrimSpace(req.EventID); id != "" {
		if _, err := uuid.Parse(id); err == nil {
			eventID = &id
		}
	}
	tx, err := h.pool.Begin(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save")
	}
	defer tx.Rollback(ctx)

	// The same report sent twice (answer lost on the way): nothing more to do.
	var already bool
	_ = tx.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM offline_unlock_codes
		WHERE machine_uuid = $1 AND request_code = $2 AND used_at = $3)`, mid, code, usedAt).Scan(&already)
	if already {
		return c.JSON(http.StatusOK, map[string]any{"ok": true, "known": true})
	}
	var by, byName string
	var lockID *int64
	issued := true
	err = tx.QueryRow(ctx, `
		UPDATE offline_unlock_codes SET used_at = $3, event_id = $4::uuid
		WHERE id = (SELECT id FROM offline_unlock_codes
		            WHERE machine_uuid = $1 AND request_code = $2 AND used_at IS NULL
		            ORDER BY issued_at DESC LIMIT 1)
		RETURNING issued_by, issued_by_name, lock_id`, mid, code, usedAt, eventID).Scan(&by, &byName, &lockID)
	if errors.Is(err, pgx.ErrNoRows) {
		// The PC accepted a code this server has no record of giving (database moved or restored).
		issued = false
		_, err = tx.Exec(ctx, `
			INSERT INTO offline_unlock_codes (machine_uuid, request_code, issued_at, event_id, used_at)
			VALUES ($1, $2, $3, $4::uuid, $3)`, mid, code, usedAt, eventID)
	}
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save")
	}
	if eventID != nil || lockID != nil {
		if _, err := tx.Exec(ctx, `
			UPDATE screen_guard_locks SET
				unlocked_by  = CASE WHEN unlocked_at IS NULL THEN $3 ELSE unlocked_by END,
				unlock_note  = CASE WHEN unlocked_at IS NULL THEN $4 ELSE unlock_note END,
				unlocked_at  = COALESCE(unlocked_at, $5),
				delivered_at = COALESCE(delivered_at, $5),
				applied_at   = COALESCE(applied_at, $5)
			WHERE ($1::uuid IS NOT NULL AND event_id = $1::uuid) OR ($1::uuid IS NULL AND id = $2)`,
			eventID, lockID, by, offlineUnlockNote, usedAt); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to save")
		}
	}
	emp, deviceMachineID, regMachineID := h.currentDevice(ctx, mid)
	if eventID != nil {
		var e string
		if tx.QueryRow(ctx, `SELECT employee_id FROM screen_guard_locks WHERE event_id = $1::uuid`, *eventID).Scan(&e) == nil && e != "" {
			emp = e
		}
	}
	machineID := deviceMachineID
	if machineID == "" {
		machineID = regMachineID
	}
	sev, note := "medium", "The PC was unlocked with a phone code while it had no network. Code given by "+byName+"."
	if !issued {
		sev, note = "high", "The PC was unlocked with a phone code while it had no network, but this server has no record of giving that code."
	}
	if _, err := tx.Exec(ctx, `
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		VALUES (gen_random_uuid(), $1, $2, 'offline_unlock_used', $3, 'alerted', $4, 'open', $5)`,
		clip(emp, 50), machineID, sev, usedAt, clip(note, 1000)); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save")
	}
	if err := tx.Commit(ctx); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save")
	}
	return c.JSON(http.StatusOK, map[string]any{"ok": true})
}
