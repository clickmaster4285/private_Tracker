package handlers

// One-time password sign-in at the Face Gate screen (migration 122).
//
//   POST /api/v1/machines/:id/assignments/:employeeId/gate-otp   (JWT, company admin only)
//       {"minutes": 5..60 (optional, default 10)}
//       → {"code": "1234 5678", "expiresAt", "employeeId", "windowsUser", "minutes"}
//       The password is shown ONCE; only its SHA-256 is stored. A new password ends every
//       earlier unused one of the same employee on the same PC.
//
//   POST /api/v1/machines/self/gate-otp/verify                   (machine token)
//       {"user": "<Windows user name or employee id>", "code": "12345678"}
//       → {"ok": true, "employeeId", "windowsUser"} | {"ok": false, "error", "message"}
//       Called by the PC's service when someone types a user name + password on the gate screen
//       (F2). Works once; 5 wrong passwords end the password. The PC then opens that employee's
//       Windows profile through the same checks as a recognised face (shift, PC in use).
//
// Every issue / use / lock-out writes one dlp_alerts row (gate_otp_issued / gate_otp_used /
// gate_otp_locked) → live feed + /alerts history.

import (
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"errors"
	"fmt"
	"math/big"
	"net/http"
	"strings"
	"time"

	"github.com/google/uuid"
	"github.com/jackc/pgx/v5"
	"github.com/labstack/echo/v4"
)

const (
	gateOtpDigits         = 8
	gateOtpDefaultMinutes = 10
	gateOtpMinMinutes     = 5
	gateOtpMaxMinutes     = 60
	gateOtpMaxFails       = 5
)

// One message for every refusal that could tell a stranger something (unknown user, wrong
// password, expired, already used): the screen never says which part was wrong.
const gateOtpRefusedMessage = "Wrong user name or one-time password, or the password has ended. Ask your administrator for a new one."

// newGateOtpCode returns gateOtpDigits random decimal digits (crypto/rand).
func newGateOtpCode() (string, error) {
	var b strings.Builder
	ten := big.NewInt(10)
	for i := 0; i < gateOtpDigits; i++ {
		n, err := rand.Int(rand.Reader, ten)
		if err != nil {
			return "", err
		}
		b.WriteByte(byte('0' + n.Int64()))
	}
	return b.String(), nil
}

// normalizeGateOtpCode keeps the digits only ("1234 5678", "1234-5678" → "12345678").
// Anything that is not exactly gateOtpDigits digits → "".
func normalizeGateOtpCode(s string) string {
	var b strings.Builder
	for _, r := range s {
		switch {
		case r >= '0' && r <= '9':
			b.WriteRune(r)
		case r == ' ' || r == '-' || r == '\t':
		default:
			return ""
		}
	}
	if b.Len() != gateOtpDigits {
		return ""
	}
	return b.String()
}

// hashGateOtp binds the password to its PC: the same digits on another PC give another hash.
func hashGateOtp(machineUUID, code string) string {
	h := sha256.Sum256([]byte(strings.ToLower(strings.TrimSpace(machineUUID)) + "|" + code))
	return hex.EncodeToString(h[:])
}

// gateOtpDisplay groups the digits for reading aloud ("12345678" → "1234 5678").
func gateOtpDisplay(code string) string {
	if len(code) != gateOtpDigits {
		return code
	}
	return code[:gateOtpDigits/2] + " " + code[gateOtpDigits/2:]
}

// gateOtpMinutes validates the optional lifetime. Absent / 0 → the default.
func gateOtpMinutes(m *int) (int, error) {
	if m == nil || *m == 0 {
		return gateOtpDefaultMinutes, nil
	}
	if *m < gateOtpMinMinutes || *m > gateOtpMaxMinutes {
		return 0, fmt.Errorf("minutes must be %d to %d", gateOtpMinMinutes, gateOtpMaxMinutes)
	}
	return *m, nil
}

// IssueGateOtp handles POST /api/v1/machines/:id/assignments/:employeeId/gate-otp.
func (h *MachineHandler) IssueGateOtp(c echo.Context) error {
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
		return apiErr(c, http.StatusForbidden, "Only the company admin can create a one-time password")
	}
	mid := strings.TrimSpace(c.Param("id"))
	if _, err := uuid.Parse(mid); err != nil {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	emp := strings.TrimSpace(c.Param("employeeId"))
	var req struct {
		Minutes *int `json:"minutes"`
	}
	_ = c.Bind(&req) // an empty body is fine
	minutes, err := gateOtpMinutes(req.Minutes)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, err.Error())
	}
	by := "an administrator"
	if u != nil {
		if n := strings.TrimSpace(u.Name); n != "" {
			by = n
		} else if e := strings.TrimSpace(u.Email); e != "" {
			by = e
		}
	}

	tx, err := h.pool.Begin(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	defer tx.Rollback(ctx) // no-op after Commit

	var (
		status, winUser, empName, host, regID string
		faceGate, gone                        bool
	)
	err = tx.QueryRow(ctx, `
		SELECT a.status, a.windows_user, (e.employee_id IS NULL OR e.deleted_at IS NOT NULL),
		       COALESCE(e.name, ''), m.hostname, m.machine_id, m.face_gate
		FROM machine_assignments a
		JOIN machines m ON m.id = a.machine_uuid
		LEFT JOIN employees e ON e.employee_id = a.employee_id
		WHERE a.machine_uuid = $1 AND a.employee_id = $2 AND a.status <> 'removed'`, mid, emp).
		Scan(&status, &winUser, &gone, &empName, &host, &regID, &faceGate)
	if errors.Is(err, pgx.ErrNoRows) {
		var exists bool
		_ = tx.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machines WHERE id = $1)`, mid).Scan(&exists)
		if !exists {
			return apiErr(c, http.StatusNotFound, "PC not found")
		}
		return apiErr(c, http.StatusNotFound, "This employee is not assigned to this PC")
	}
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load the assignment")
	}
	switch {
	case gone || status == "removing":
		return apiErr(c, http.StatusNotFound, "This employee is being removed from this PC")
	case status != "created" || strings.TrimSpace(winUser) == "":
		return apiErr(c, http.StatusConflict, "The Windows account of this employee is not ready on this PC yet")
	case !faceGate:
		return apiErr(c, http.StatusConflict, "Face Gate is off for this PC, so there is no gate screen to type a password on")
	}

	code, err := newGateOtpCode()
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to create a password")
	}
	// Only the newest password works.
	if _, err := tx.Exec(ctx, `
		UPDATE machine_gate_otps SET expires_at = NOW()
		WHERE machine_uuid = $1 AND employee_id = $2 AND used_at IS NULL AND expires_at > NOW()`, mid, emp); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	var expiresAt time.Time
	if err := tx.QueryRow(ctx, `
		INSERT INTO machine_gate_otps (machine_uuid, employee_id, code_hash, created_by, expires_at)
		VALUES ($1, $2, $3, $4, NOW() + make_interval(mins => $5))
		RETURNING expires_at`, mid, emp, hashGateOtp(mid, code), userID, minutes).Scan(&expiresAt); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	note := fmt.Sprintf("One-time sign-in password created by %s for %s on %s. It works once, for %d minutes.",
		by, trackingWho(empName, emp), gateOtpHost(host), minutes)
	if _, err := tx.Exec(ctx, `
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		VALUES (gen_random_uuid(), $1, $2, 'gate_otp_issued', 'low', 'alerted', NOW(), 'resolved', $3)`,
		clip(emp, 50), regID, clip(note, 1000)); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to record the change: "+err.Error())
	}
	if err := tx.Commit(ctx); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	return c.JSON(http.StatusOK, map[string]any{
		"code":        gateOtpDisplay(code),
		"expiresAt":   expiresAt,
		"minutes":     minutes,
		"employeeId":  emp,
		"windowsUser": winUser,
	})
}

func gateOtpHost(host string) string {
	if strings.TrimSpace(host) == "" {
		return "this PC"
	}
	return strings.TrimSpace(host)
}

func gateOtpRefused(c echo.Context, code string) error {
	return c.JSON(http.StatusOK, map[string]any{"ok": false, "error": code, "message": gateOtpRefusedMessage})
}

// VerifyGateOtp handles POST /api/v1/machines/self/gate-otp/verify (machine token).
func (h *MachineHandler) VerifyGateOtp(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	var req struct {
		User string `json:"user"`
		Code string `json:"code"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	user := strings.TrimSpace(req.User)
	code := normalizeGateOtpCode(req.Code)
	if user == "" || len(user) > 100 {
		return gateOtpRefused(c, "refused")
	}

	tx, err := h.pool.Begin(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to check the password")
	}
	defer tx.Rollback(ctx) // no-op after Commit

	var emp, winUser, empName, host, regID string
	err = tx.QueryRow(ctx, `
		SELECT a.employee_id, a.windows_user, COALESCE(e.name, ''), m.hostname, m.machine_id
		FROM machine_assignments a
		JOIN machines m ON m.id = a.machine_uuid
		JOIN employees e ON e.employee_id = a.employee_id AND e.deleted_at IS NULL
		WHERE a.machine_uuid = $1 AND a.status = 'created'
		  AND (lower(a.windows_user) = lower($2) OR lower(a.employee_id) = lower($2))
		ORDER BY (lower(a.windows_user) = lower($2)) DESC
		LIMIT 1`, mid, user).Scan(&emp, &winUser, &empName, &host, &regID)
	if errors.Is(err, pgx.ErrNoRows) {
		return gateOtpRefused(c, "refused")
	}
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to check the password")
	}

	var (
		rowID, hash string
		fails       int
	)
	err = tx.QueryRow(ctx, `
		SELECT id::text, code_hash, failed_attempts FROM machine_gate_otps
		WHERE machine_uuid = $1 AND employee_id = $2 AND used_at IS NULL AND expires_at > NOW()
		ORDER BY created_at DESC
		LIMIT 1
		FOR UPDATE`, mid, emp).Scan(&rowID, &hash, &fails)
	if errors.Is(err, pgx.ErrNoRows) {
		return gateOtpRefused(c, "refused")
	}
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to check the password")
	}

	who := trackingWho(empName, emp)
	match := code != "" && subtle.ConstantTimeCompare([]byte(hashGateOtp(mid, code)), []byte(hash)) == 1
	if !match {
		fails++
		locked := fails >= gateOtpMaxFails
		if _, err := tx.Exec(ctx, `
			UPDATE machine_gate_otps SET failed_attempts = $2,
				expires_at = CASE WHEN $3::boolean THEN NOW() ELSE expires_at END
			WHERE id = $1`, rowID, fails, locked); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to check the password")
		}
		if locked {
			note := fmt.Sprintf("%d wrong one-time passwords were typed for %s on %s. The password was ended; a new one is needed.",
				fails, who, gateOtpHost(host))
			if _, err := tx.Exec(ctx, `
				INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
				VALUES (gen_random_uuid(), $1, $2, 'gate_otp_locked', 'high', 'blocked', NOW(), 'open', $3)`,
				clip(emp, 50), regID, clip(note, 1000)); err != nil {
				return apiErr(c, http.StatusInternalServerError, "Failed to check the password")
			}
		}
		if err := tx.Commit(ctx); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to check the password")
		}
		if locked {
			return c.JSON(http.StatusOK, map[string]any{"ok": false, "error": "locked",
				"message": "Too many wrong passwords. This one-time password has ended. Ask your administrator for a new one."})
		}
		return gateOtpRefused(c, "refused")
	}

	if _, err := tx.Exec(ctx, `UPDATE machine_gate_otps SET used_at = NOW() WHERE id = $1`, rowID); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to check the password")
	}
	note := fmt.Sprintf("%s signed in on %s with a one-time password (no face check).", who, gateOtpHost(host))
	if _, err := tx.Exec(ctx, `
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		VALUES (gen_random_uuid(), $1, $2, 'gate_otp_used', 'medium', 'alerted', NOW(), 'open', $3)`,
		clip(emp, 50), regID, clip(note, 1000)); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to check the password")
	}
	if err := tx.Commit(ctx); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to check the password")
	}
	return c.JSON(http.StatusOK, map[string]any{"ok": true, "employeeId": emp, "windowsUser": winUser})
}
