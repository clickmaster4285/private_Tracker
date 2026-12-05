package handlers

// "Remove restrictions" for ONE employee on ONE PC (migration 103).
//
//   PUT /api/v1/machines/:id/assignments/:employeeId/tracking   (JWT, company admin only)
//       {"stopped": true|false, "minutes": 15..1440 (optional; absent / 0 = until an admin re-adds them)}
//
// Stored on machine_assignments.tracking_stopped*. While that employee is the one signed in at the
// PC, the PC's DlpService pauses every blocker and the tracker in that Windows account records
// nothing (PC client 0.0.20+). The PC reads the switch from /machines/self/sync
// (accounts[].trackingStopped / trackingStoppedUntil) and is woken through its long-poll (notify),
// so it applies in ~1-2 s while online. Every real remove / re-add writes one dlp_alerts row
// (tracking_stopped / tracking_started) → live feed + /alerts history. A removal with an end time
// is reset by StartTrackingStopSweep (every 60 s); the PC also expires it locally at that time.

import (
	"context"
	"errors"
	"fmt"
	"log"
	"net/http"
	"strconv"
	"strings"
	"time"

	"github.com/google/uuid"
	"github.com/jackc/pgx/v5"
	"github.com/labstack/echo/v4"
)

// PCs older than this ignore accounts[].trackingStopped (the web disables "Remove restrictions").
var trackingStopMinVersion = [3]int{0, 0, 20}

// "Remove restrictions for N minutes": allowed range. Absent / 0 = until an admin re-adds them.
const (
	trackingStopMinMinutes = 15
	trackingStopMaxMinutes = 1440
)

// trackingActiveSQL: the restrictions of assignment row "a" are removed right now — the switch is
// on and its end time (if any) has not passed. The one rule for GET /machines, the PC sync and the PUT.
const trackingActiveSQL = `(a.tracking_stopped AND (a.tracking_stopped_until IS NULL OR a.tracking_stopped_until > NOW()))`

// trackingUserJoinSQL resolves the admin who removed the restrictions (users.id stored as text).
const trackingUserJoinSQL = `LEFT JOIN users u ON a.tracking_stopped_by <> '' AND u.id::text = a.tracking_stopped_by`

// trackingColsSQL projects the removal as it is in effect right now: stopped, stopped_at,
// stopped_by (admin display name; needs trackingUserJoinSQL), stopped_until. Not in effect (never
// removed, re-added, or its end time passed) → false, NULL, empty name, NULL.
const trackingColsSQL = trackingActiveSQL + `,
	CASE WHEN ` + trackingActiveSQL + ` THEN a.tracking_stopped_at END,
	CASE WHEN ` + trackingActiveSQL + ` THEN COALESCE(NULLIF(u.name, ''), NULLIF(u.email, ''),
		CASE WHEN a.tracking_stopped_by <> '' THEN 'an administrator' END, '') ELSE '' END,
	CASE WHEN ` + trackingActiveSQL + ` THEN a.tracking_stopped_until END`

// trackingExpirySQL resets removals whose end time has passed — ONE statement: switch off, one
// tracking_started alert per row (occurred_at = the end time), and the PCs to wake are returned.
// $1 = one assignment id (the PUT, before it reads the row) or NULL (the 60 s sweep: every row).
// SKIP LOCKED: a row an admin is changing right now is left to that request / the next pass.
const trackingExpirySQL = `
	WITH due AS (
		SELECT a.id, a.tracking_stopped_until AS until, a.tracking_stopped_by AS by_id
		FROM machine_assignments a
		WHERE a.tracking_stopped AND a.tracking_stopped_until IS NOT NULL AND a.tracking_stopped_until <= NOW()
		  AND ($1::uuid IS NULL OR a.id = $1::uuid)
		FOR UPDATE SKIP LOCKED
	), reset AS (
		UPDATE machine_assignments a SET
			tracking_stopped = FALSE, tracking_stopped_at = NULL, tracking_stopped_by = '',
			tracking_stopped_until = NULL, updated_at = NOW()
		FROM due
		WHERE a.id = due.id AND a.tracking_stopped AND a.tracking_stopped_until <= NOW()
		RETURNING a.machine_uuid, a.employee_id, due.until, due.by_id
	), alerts AS (
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		SELECT gen_random_uuid(), r.employee_id, m.machine_id, 'tracking_started', 'low', 'alerted', r.until, 'resolved',
		       left(format('Restrictions came back on automatically (time ended) for %s on %s.%s Blocking and monitoring are back.',
		                   CASE WHEN COALESCE(e.name, '') <> '' THEN e.name || ' (' || r.employee_id || ')' ELSE r.employee_id END,
		                   COALESCE(NULLIF(m.hostname, ''), 'this PC'),
		                   CASE WHEN r.by_id <> '' THEN ' They had been removed by '
		                        || COALESCE(NULLIF(u.name, ''), NULLIF(u.email, ''), 'an administrator') || '.' ELSE '' END), 1000)
		FROM reset r
		JOIN machines m ON m.id = r.machine_uuid
		LEFT JOIN employees e ON e.employee_id = r.employee_id
		LEFT JOIN users u ON r.by_id <> '' AND u.id::text = r.by_id
	)
	SELECT r.machine_uuid::text FROM reset r`

type trackingStateView struct {
	EmployeeID           string     `json:"employeeId"`
	TrackingStopped      bool       `json:"trackingStopped"`
	TrackingStoppedAt    *time.Time `json:"trackingStoppedAt"`
	TrackingStoppedBy    string     `json:"trackingStoppedBy"`    // admin display name
	TrackingStoppedUntil *time.Time `json:"trackingStoppedUntil"` // null = until an admin re-adds them
	Changed              bool       `json:"changed"`              // false = nothing changed (no alert, PC not woken)
}

// SetTracking handles PUT /api/v1/machines/:id/assignments/:employeeId/tracking.
func (h *MachineHandler) SetTracking(c echo.Context) error {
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
		return apiErr(c, http.StatusForbidden, "Only the company admin can remove or re-add restrictions")
	}
	mid := strings.TrimSpace(c.Param("id"))
	if _, err := uuid.Parse(mid); err != nil {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	emp := strings.TrimSpace(c.Param("employeeId"))
	var req struct {
		Stopped *bool `json:"stopped"`
		Minutes *int  `json:"minutes"`
	}
	if err := c.Bind(&req); err != nil || req.Stopped == nil {
		return apiErr(c, http.StatusBadRequest, "stopped (true or false) is required; minutes is an optional whole number")
	}
	stop := *req.Stopped
	minutes := 0
	if stop {
		if minutes, err = trackingStopMinutes(req.Minutes); err != nil {
			return apiErr(c, http.StatusBadRequest, err.Error())
		}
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

	// A removal whose end time already passed (sweep not run yet) is closed first, exactly like the
	// sweep closes it — so the history keeps its "came back on automatically" row and the decision
	// below only ever sees a removal that is still in effect.
	var rowID string
	err = tx.QueryRow(ctx, `SELECT id::text FROM machine_assignments
		WHERE machine_uuid = $1 AND employee_id = $2 AND status <> 'removed'`, mid, emp).Scan(&rowID)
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
	exp, err := tx.Query(ctx, trackingExpirySQL, rowID)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	expired := false
	for exp.Next() {
		expired = true
	}
	exp.Close()
	if err := exp.Err(); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}

	var (
		status, empName, host, regID string
		removing                     bool
		cur                          trackingRow
		dbNow                        time.Time
	)
	err = tx.QueryRow(ctx, `
		SELECT a.status, (e.employee_id IS NULL OR e.deleted_at IS NOT NULL),
		       a.tracking_stopped, a.tracking_stopped_until,
		       COALESCE(e.name, ''), m.hostname, m.machine_id, NOW()
		FROM machine_assignments a
		JOIN machines m ON m.id = a.machine_uuid
		LEFT JOIN employees e ON e.employee_id = a.employee_id
		WHERE a.id = $1
		FOR UPDATE OF a`, rowID).Scan(&status, &removing, &cur.Stopped, &cur.Until, &empName, &host, &regID, &dbNow)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load the assignment")
	}
	switch {
	case status == "removed": // unassigned while this request was running
		return apiErr(c, http.StatusNotFound, "This employee is not assigned to this PC")
	case status == "removing" || removing:
		return apiErr(c, http.StatusNotFound, "This employee is being removed from this PC")
	}

	ch := decideTracking(cur, stop, minutes, dbNow)
	if ch.Write {
		if stop {
			_, err = tx.Exec(ctx, `
				UPDATE machine_assignments SET
					tracking_stopped       = TRUE,
					tracking_stopped_at    = CASE WHEN $2::boolean THEN tracking_stopped_at ELSE NOW() END,
					tracking_stopped_by    = CASE WHEN $2::boolean THEN tracking_stopped_by ELSE $3::text END,
					tracking_stopped_until = $4,
					updated_at             = NOW()
				WHERE id = $1`, rowID, ch.KeepStart, userID, ch.Until)
		} else {
			_, err = tx.Exec(ctx, `
				UPDATE machine_assignments SET
					tracking_stopped = FALSE, tracking_stopped_at = NULL, tracking_stopped_by = '',
					tracking_stopped_until = NULL, updated_at = NOW()
				WHERE id = $1`, rowID)
		}
		if err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
		}
	}

	who := trackingWho(empName, emp)
	var note, typ, sev string
	switch {
	case ch.AlertStopped:
		typ, sev, note = "tracking_stopped", "medium", trackingStoppedNote(who, empName, emp, host, by, minutes, ch.Until)
	case ch.AlertStarted:
		typ, sev, note = "tracking_started", "low", trackingStartedNote(who, host, by)
	}
	if typ != "" {
		// machine_id = the PC's registration id, so the feed / alert list resolve the PC name
		// (AlertPcNameSQL). status 'resolved' = an audit entry, nothing to triage.
		if _, err := tx.Exec(ctx, `
			INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
			VALUES (gen_random_uuid(), $1, $2, $3, $4, 'alerted', NOW(), 'resolved', $5)`,
			clip(emp, 50), regID, typ, sev, clip(note, 1000)); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to record the change: "+err.Error())
		}
	} else if ch.Write && ch.KeepStart {
		log.Printf("[machines] %s changed when the restrictions come back for %s on %s: %s", by, who, host, trackingUntilText(minutes, ch.Until))
	}

	v := trackingStateView{EmployeeID: emp, Changed: ch.Write}
	if err := tx.QueryRow(ctx, `SELECT `+trackingColsSQL+`
		FROM machine_assignments a `+trackingUserJoinSQL+`
		WHERE a.id = $1`, rowID).Scan(&v.TrackingStopped, &v.TrackingStoppedAt, &v.TrackingStoppedBy, &v.TrackingStoppedUntil); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load the assignment")
	}
	if err := tx.Commit(ctx); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	if ch.Write || expired {
		h.notify(mid) // wakes the PC's /self/wait (or marks it dirty) + pushes machine_changed to open PCs pages
	}
	return c.JSON(http.StatusOK, v)
}

// StartTrackingStopSweep resets removals whose end time has passed, every `every` (one SQL
// statement per pass, one goroutine): restrictions on again, one tracking_started alert per
// employee, and each affected PC is woken. The PC already expired the entry locally at that
// time; this keeps the server, the web and a PC that was offline in step.
func (h *MachineHandler) StartTrackingStopSweep(ctx context.Context, every time.Duration) {
	if every <= 0 {
		every = time.Minute
	}
	go func() {
		// First pass soon after start: catches end times that passed while the API was down.
		t := time.NewTimer(10 * time.Second)
		defer t.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-t.C:
			}
			n, err := h.expireTrackingStops(ctx)
			if err != nil && ctx.Err() == nil {
				log.Printf("[machines] restrictions end-time sweep: %v", err)
			} else if n > 0 {
				log.Printf("[machines] restrictions came back on automatically for %d employee(s) (time ended)", n)
			}
			t.Reset(every)
		}
	}()
}

// expireTrackingStops runs one sweep pass and wakes the PCs it changed. Returns the rows reset.
func (h *MachineHandler) expireTrackingStops(ctx context.Context) (int, error) {
	qctx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	rows, err := h.pool.Query(qctx, trackingExpirySQL, nil)
	if err != nil {
		return 0, err
	}
	n := 0
	seen := map[string]bool{}
	var mids []string
	for rows.Next() {
		var mid string
		if rows.Scan(&mid) != nil {
			continue
		}
		n++
		if !seen[mid] {
			seen[mid] = true
			mids = append(mids, mid)
		}
	}
	rows.Close()
	if err := rows.Err(); err != nil {
		return n, err
	}
	for _, mid := range mids {
		h.notify(mid)
	}
	return n, nil
}

// ─── Pure helpers (unit-tested in machine_tracking_test.go) ─────────────────

// trackingRow is the stored switch of one assignment.
type trackingRow struct {
	Stopped bool
	Until   *time.Time
}

// active: the restrictions are removed right now (same rule as trackingActiveSQL).
func (r trackingRow) active(now time.Time) bool {
	return r.Stopped && (r.Until == nil || r.Until.After(now))
}

// trackingChange is what one PUT does to the stored row.
type trackingChange struct {
	Write        bool       // the row is updated (→ changed:true, the PC is woken)
	Until        *time.Time // new end time (remove only; nil = until an admin re-adds them)
	KeepStart    bool       // a removal already in effect only gets a new end time: keep _at / _by
	AlertStopped bool       // a new removal → tracking_stopped alert
	AlertStarted bool       // an admin re-added the restrictions → tracking_started alert
}

// decideTracking: remove (stop=true, minutes 0 = no end) or re-add (stop=false) against the
// stored row at time now. Only a real change writes; only a new removal or a re-add of one in
// effect is an alert. Changing the end of a removal in effect is a change without an alert.
func decideTracking(cur trackingRow, stop bool, minutes int, now time.Time) trackingChange {
	active := cur.active(now)
	if !stop {
		// Clearing a removal whose end time already passed is housekeeping, not an admin action.
		return trackingChange{Write: cur.Stopped || cur.Until != nil, AlertStarted: active}
	}
	var until *time.Time
	if minutes > 0 {
		t := now.Add(time.Duration(minutes) * time.Minute)
		until = &t
	}
	if !active {
		return trackingChange{Write: true, Until: until, AlertStopped: true}
	}
	if cur.Until == nil && until == nil {
		return trackingChange{} // already removed until re-added
	}
	return trackingChange{Write: true, Until: until, KeepStart: true}
}

// trackingStopMinutes validates the optional "minutes": absent / 0 = no end, else 15..1440.
func trackingStopMinutes(m *int) (int, error) {
	if m == nil || *m == 0 {
		return 0, nil
	}
	if *m < trackingStopMinMinutes || *m > trackingStopMaxMinutes {
		return 0, fmt.Errorf("Choose from %d to %d minutes, or leave minutes out to remove the restrictions until you re-add them",
			trackingStopMinMinutes, trackingStopMaxMinutes)
	}
	return *m, nil
}

// trackingDurationText: 30 → "30 minutes", 60 → "1 hour", 120 → "2 hours", 90 → "1 h 30 min".
func trackingDurationText(minutes int) string {
	switch {
	case minutes <= 0:
		return ""
	case minutes == 60:
		return "1 hour"
	case minutes%60 == 0:
		return fmt.Sprintf("%d hours", minutes/60)
	case minutes < 60:
		return fmt.Sprintf("%d minutes", minutes)
	default:
		return fmt.Sprintf("%d h %d min", minutes/60, minutes%60)
	}
}

// trackingUntilText: "for 1 hour (until 4 Dec 17:30 PKT)" or "until an administrator re-adds them".
func trackingUntilText(minutes int, until *time.Time) string {
	if minutes <= 0 || until == nil {
		return "until an administrator re-adds them"
	}
	return fmt.Sprintf("for %s (until %s)", trackingDurationText(minutes), until.Local().Format("2 Jan 15:04 MST"))
}

// trackingWho: "Fahad (EMP-10004)", or the employee id alone when the name is unknown.
func trackingWho(name, employeeID string) string {
	if n := strings.TrimSpace(name); n != "" {
		return n + " (" + employeeID + ")"
	}
	return employeeID
}

func trackingStoppedNote(who, name, employeeID, host, by string, minutes int, until *time.Time) string {
	first := strings.TrimSpace(name)
	if first == "" {
		first = employeeID
	}
	if host == "" {
		host = "this PC"
	}
	return fmt.Sprintf("Restrictions removed for %s on %s by %s %s. While %s is the one signed in at this PC nothing "+
		"is recorded and nothing is blocked: tracking, screenshots, webcam / live view, ScreenGuard, face lock, policy screen, "+
		"internet / app / USB / port / download / upload / delete / startup blocks, antivirus guard and sign-in hours are off. "+
		"Anyone using that Windows session is unrestricted too. Other employees on this PC stay fully restricted.",
		who, host, by, trackingUntilText(minutes, until), first)
}

func trackingStartedNote(who, host, by string) string {
	if host == "" {
		host = "this PC"
	}
	return fmt.Sprintf("Restrictions re-added for %s on %s by %s. Blocking and monitoring are back.", who, host, by)
}

// versionAtLeast: "0.0.20.0" / "0.0.20" / "v0.0.20" >= want (first three numbers; a part's leading
// digits count, so "0.0.20-beta" is 0.0.20; empty / unparsable = false).
func versionAtLeast(v string, want [3]int) bool {
	v = strings.TrimPrefix(strings.TrimSpace(v), "v")
	if v == "" {
		return false
	}
	parts := strings.Split(v, ".")
	for i := 0; i < 3; i++ {
		n := 0
		if i < len(parts) {
			p := strings.TrimSpace(parts[i])
			j := 0
			for j < len(p) && p[j] >= '0' && p[j] <= '9' {
				j++
			}
			if j == 0 {
				return false
			}
			x, err := strconv.Atoi(p[:j])
			if err != nil {
				return false
			}
			n = x
		}
		if n != want[i] {
			return n > want[i]
		}
	}
	return true
}
