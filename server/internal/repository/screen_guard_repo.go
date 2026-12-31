package repository

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"strings"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
)

// ScreenGuardEvent is one row of screen_guard_events (migration 080).
type ScreenGuardEvent struct {
	ID              string          `json:"id"`
	EmployeeID      string          `json:"employeeId"`
	EmployeeName    string          `json:"employeeName"`
	MachineID       string          `json:"machineId"`
	SessionID       string          `json:"sessionId"`
	EventType       string          `json:"eventType"`
	PersonID        string          `json:"personId"`
	OccurredAt      time.Time       `json:"occurredAt"`
	FrontS          *float64        `json:"frontS"`
	PresentTotalS   float64         `json:"presentTotalS"`
	AbsentTotalS    float64         `json:"absentTotalS"`
	CaptureProb     *float64        `json:"captureProb"`
	Payload         json.RawMessage `json:"payload"`
	SnapshotRelPath string          `json:"-"`
	SnapshotBytes   int             `json:"snapshotBytes"`
	HasSnapshot     bool            `json:"hasSnapshot"`
	// Desktop screenshot taken with the alert (migration 083).
	ScreenRelPath string `json:"-"`
	ScreenBytes   int    `json:"screenBytes"`
	HasScreen     bool   `json:"hasScreen"`
	SyncedAt        time.Time       `json:"syncedAt"`
}

// ScreenGuardListFilter narrows GET /screen-guard/events (cursor = occurred_at of the last row).
type ScreenGuardListFilter struct {
	EmployeeID string
	EventTypes []string
	From       *time.Time
	To         *time.Time
	Cursor     *time.Time
	CursorID   string
	Limit      int
}

// ScreenGuardSummary is the per-range roll-up for the admin page tiles.
type ScreenGuardSummary struct {
	Alerts         int        `json:"alerts"`
	Sessions       int        `json:"sessions"`
	Employees      int        `json:"employees"`
	PresentTotalS  float64    `json:"presentTotalS"`
	AbsentTotalS   float64    `json:"absentTotalS"`
	LastAlertAt    *time.Time `json:"lastAlertAt"`
	MaxCaptureProb float64    `json:"maxCaptureProb"`
}

type ScreenGuardRepo struct {
	pool *pgxpool.Pool
}

func NewScreenGuardRepo(pool *pgxpool.Pool) *ScreenGuardRepo {
	return &ScreenGuardRepo{pool: pool}
}

const screenGuardCols = `e.id::text, e.employee_id, COALESCE(emp.name, ''), e.machine_id, e.session_id::text, e.event_type,
	e.person_id, e.occurred_at, e.front_s, e.present_total_s, e.absent_total_s, e.capture_prob, e.payload,
	e.snapshot_rel_path, e.snapshot_bytes, e.screen_rel_path, e.screen_bytes, e.synced_at`

func scanScreenGuardEvent(row pgx.Row) (*ScreenGuardEvent, error) {
	var r ScreenGuardEvent
	var payload []byte
	if err := row.Scan(&r.ID, &r.EmployeeID, &r.EmployeeName, &r.MachineID, &r.SessionID, &r.EventType,
		&r.PersonID, &r.OccurredAt, &r.FrontS, &r.PresentTotalS, &r.AbsentTotalS, &r.CaptureProb, &payload,
		&r.SnapshotRelPath, &r.SnapshotBytes, &r.ScreenRelPath, &r.ScreenBytes, &r.SyncedAt); err != nil {
		return nil, err
	}
	r.Payload = json.RawMessage(payload)
	r.HasSnapshot = r.SnapshotRelPath != ""
	r.HasScreen = r.ScreenRelPath != ""
	return &r, nil
}

// Get returns one event or nil.
func (r *ScreenGuardRepo) Get(ctx context.Context, id string) (*ScreenGuardEvent, error) {
	row := r.pool.QueryRow(ctx, `SELECT `+screenGuardCols+`
		FROM screen_guard_events e LEFT JOIN employees emp ON emp.employee_id = e.employee_id
		WHERE e.id = $1::uuid`, id)
	ev, err := scanScreenGuardEvent(row)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	return ev, err
}

// Insert stores the event; a replay of an existing id is a no-op (returns inserted=false).
func (r *ScreenGuardRepo) Insert(ctx context.Context, ev *ScreenGuardEvent) (bool, error) {
	payload := ev.Payload
	if len(payload) == 0 || !json.Valid(payload) {
		payload = json.RawMessage(`{}`)
	}
	tag, err := r.pool.Exec(ctx, `
		INSERT INTO screen_guard_events (id, employee_id, machine_id, session_id, event_type, person_id,
			occurred_at, front_s, present_total_s, absent_total_s, capture_prob, payload,
			snapshot_rel_path, snapshot_bytes, screen_rel_path, screen_bytes)
		VALUES ($1::uuid, $2, $3, $4::uuid, $5, $6, $7, $8, $9, $10, $11, $12::jsonb, $13, $14, $15, $16)
		ON CONFLICT (id) DO NOTHING`,
		ev.ID, ev.EmployeeID, ev.MachineID, ev.SessionID, ev.EventType, ev.PersonID, ev.OccurredAt,
		ev.FrontS, ev.PresentTotalS, ev.AbsentTotalS, ev.CaptureProb, string(payload),
		ev.SnapshotRelPath, ev.SnapshotBytes, ev.ScreenRelPath, ev.ScreenBytes)
	if err != nil {
		return false, err
	}
	return tag.RowsAffected() > 0, nil
}

func screenGuardWhere(f ScreenGuardListFilter) (string, []any) {
	conds := []string{"1=1"}
	args := []any{}
	add := func(cond string, v any) {
		args = append(args, v)
		conds = append(conds, fmt.Sprintf(cond, len(args)))
	}
	if f.EmployeeID != "" {
		add("e.employee_id = $%d", f.EmployeeID)
	}
	if len(f.EventTypes) > 0 {
		add("e.event_type = ANY($%d)", f.EventTypes)
	}
	if f.From != nil {
		add("e.occurred_at >= $%d", *f.From)
	}
	if f.To != nil {
		add("e.occurred_at <= $%d", *f.To)
	}
	return strings.Join(conds, " AND "), args
}

// List returns the newest events first (keyset on occurred_at, id).
func (r *ScreenGuardRepo) List(ctx context.Context, f ScreenGuardListFilter) ([]ScreenGuardEvent, error) {
	if f.Limit <= 0 || f.Limit > 200 {
		f.Limit = 40
	}
	where, args := screenGuardWhere(f)
	if f.Cursor != nil {
		args = append(args, *f.Cursor, f.CursorID)
		where += fmt.Sprintf(" AND (e.occurred_at, e.id::text) < ($%d, $%d)", len(args)-1, len(args))
	}
	args = append(args, f.Limit)
	rows, err := r.pool.Query(ctx, `SELECT `+screenGuardCols+`
		FROM screen_guard_events e LEFT JOIN employees emp ON emp.employee_id = e.employee_id
		WHERE `+where+`
		ORDER BY e.occurred_at DESC, e.id::text DESC
		LIMIT $`+fmt.Sprint(len(args)), args...)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := []ScreenGuardEvent{}
	for rows.Next() {
		ev, err := scanScreenGuardEvent(rows)
		if err != nil {
			return nil, err
		}
		out = append(out, *ev)
	}
	return out, rows.Err()
}

// Summary rolls up alerts and presence for the same filter (types ignored). Presence per
// session is its newest running total, so sessions are not double-counted.
func (r *ScreenGuardRepo) Summary(ctx context.Context, f ScreenGuardListFilter) (*ScreenGuardSummary, error) {
	f.EventTypes = nil
	where, args := screenGuardWhere(f)
	var s ScreenGuardSummary
	err := r.pool.QueryRow(ctx, `
		WITH ev AS (SELECT e.* FROM screen_guard_events e WHERE `+where+`),
		last_per_session AS (
			SELECT DISTINCT ON (session_id) session_id, present_total_s, absent_total_s
			FROM ev ORDER BY session_id, occurred_at DESC, present_total_s DESC
		)
		-- Alerts / last alert: every alert type (the web tile lists all four); max probability stays phone-only.
		SELECT
			(SELECT COUNT(*) FROM ev WHERE event_type IN ('CAPTURE_ALERT','PERSON_ALERT','WRISTWATCH_ALERT','EARBUDS_ALERT','USB_ALERT')),
			(SELECT COUNT(*) FROM last_per_session),
			(SELECT COUNT(DISTINCT employee_id) FROM ev),
			COALESCE((SELECT SUM(present_total_s) FROM last_per_session), 0),
			COALESCE((SELECT SUM(absent_total_s) FROM last_per_session), 0),
			(SELECT MAX(occurred_at) FROM ev WHERE event_type IN ('CAPTURE_ALERT','PERSON_ALERT','WRISTWATCH_ALERT','EARBUDS_ALERT','USB_ALERT')),
			COALESCE((SELECT MAX(capture_prob) FROM ev WHERE event_type = 'CAPTURE_ALERT'), 0)`, args...).
		Scan(&s.Alerts, &s.Sessions, &s.Employees, &s.PresentTotalS, &s.AbsentTotalS, &s.LastAlertAt, &s.MaxCaptureProb)
	if err != nil {
		return nil, err
	}
	return &s, nil
}

// ScreenGuardLock is one lock-on-capture (migration 081).
type ScreenGuardLock struct {
	ID           int64      `json:"id"`
	EventID      string     `json:"eventId"`
	EmployeeID   string     `json:"employeeId"`
	EmployeeName string     `json:"employeeName"`
	MachineID    string     `json:"machineId"`
	LockedAt     time.Time  `json:"lockedAt"`
	CaptureProb  *float64   `json:"captureProb"`
	UnlockedAt   *time.Time `json:"unlockedAt"`
	UnlockedBy   string     `json:"unlockedBy"`
	UnlockNote   string     `json:"unlockNote"`
	HasSnapshot  bool       `json:"hasSnapshot"`
	HasScreen    bool       `json:"hasScreen"`
	// Reason: capture | multiple_persons | unknown_person | camera_blocked (migration 082).
	Reason string `json:"reason"`
	// Delivery of the admin's unlock to the PC (migration 134).
	LastPollAt  *time.Time `json:"lastPollAt"`  // the PC last asked for this lock's state
	DeliveredAt *time.Time `json:"deliveredAt"` // the PC was first told "unlocked"
	AppliedAt   *time.Time `json:"appliedAt"`   // the PC confirmed the lock screen is gone (0.0.98+)
	PcName      string     `json:"pcName"`
	PcID        string     `json:"pcId"` // machines.id, for the "code for a PC with no network" dialog
	// An answer code for a PC with no network was given for this lock (migration 135).
	OfflineCodeAt *time.Time `json:"offlineCodeAt"`
	PcLastSeen  *time.Time `json:"pcLastSeenAt"` // last message of that PC's background service
	// Delivery: locked | sending | waiting_pc | delivered | applied (see LockDelivery).
	Delivery string `json:"delivery"`
}

// LockPcFresh: a PC that asked / reported this recently can receive an unlock right now.
const LockPcFresh = 45 * time.Second

// LockDelivery is the one status the web shows for a lock (pure, unit-tested).
//
//	locked      not unlocked yet
//	applied     the PC confirmed the lock screen is gone
//	delivered   the PC received the unlock (older PCs never confirm)
//	sending     unlocked, the PC is in contact: it arrives within seconds
//	waiting_pc  unlocked, the PC is not in contact: it unlocks when it reconnects
func LockDelivery(l *ScreenGuardLock, now time.Time) string {
	switch {
	case l.UnlockedAt == nil:
		return "locked"
	case l.AppliedAt != nil:
		return "applied"
	case l.DeliveredAt != nil:
		return "delivered"
	}
	fresh := func(t *time.Time) bool { return t != nil && now.Sub(*t) <= LockPcFresh }
	if fresh(l.LastPollAt) || fresh(l.PcLastSeen) {
		return "sending"
	}
	return "waiting_pc"
}

// The PC of a lock: its tracker device id → the device's computer name → the machines row.
const screenGuardLockPc = `LATERAL (
		SELECT m.id, m.hostname, m.last_seen_at FROM machines m
		WHERE m.machine_id = l.machine_id
		   OR lower(m.hostname) IN (SELECT lower(d.device_name) FROM employee_devices d
		                            WHERE d.machine_id = l.machine_id AND d.employee_id = l.employee_id)
		ORDER BY m.last_seen_at DESC NULLS LAST LIMIT 1) pc`

const screenGuardLockCols = `l.id, l.event_id::text, l.employee_id, COALESCE(emp.name, ''), l.machine_id, l.locked_at,
	l.capture_prob, l.unlocked_at, COALESCE(NULLIF(u.name, ''), l.unlocked_by), l.unlock_note,
	EXISTS(SELECT 1 FROM screen_guard_events e WHERE e.id = l.event_id AND e.snapshot_rel_path <> ''), l.reason,
	EXISTS(SELECT 1 FROM screen_guard_events e WHERE e.id = l.event_id AND e.screen_rel_path <> ''),
	l.last_poll_at, l.delivered_at, l.applied_at, COALESCE(pc.hostname, ''), pc.last_seen_at, COALESCE(pc.id::text, ''),
	(SELECT MAX(c.issued_at) FROM offline_unlock_codes c WHERE c.lock_id = l.id)`

const screenGuardLockFrom = ` FROM screen_guard_locks l
	LEFT JOIN employees emp ON emp.employee_id = l.employee_id
	LEFT JOIN users u ON u.id::text = l.unlocked_by
	LEFT JOIN ` + screenGuardLockPc + ` ON TRUE`

func scanScreenGuardLock(row pgx.Row) (*ScreenGuardLock, error) {
	var l ScreenGuardLock
	if err := row.Scan(&l.ID, &l.EventID, &l.EmployeeID, &l.EmployeeName, &l.MachineID, &l.LockedAt,
		&l.CaptureProb, &l.UnlockedAt, &l.UnlockedBy, &l.UnlockNote, &l.HasSnapshot, &l.Reason, &l.HasScreen,
		&l.LastPollAt, &l.DeliveredAt, &l.AppliedAt, &l.PcName, &l.PcLastSeen, &l.PcID, &l.OfflineCodeAt); err != nil {
		return nil, err
	}
	l.Delivery = LockDelivery(&l, time.Now())
	return &l, nil
}

// CreateLock records the lock raised by a CAPTURE_ALERT / PERSON_ALERT (idempotent on the alert id).
func (r *ScreenGuardRepo) CreateLock(ctx context.Context, ev *ScreenGuardEvent) error {
	reason := "capture"
	switch ev.EventType {
	case "WRISTWATCH_ALERT":
		reason = "wristwatch"
	case "EARBUDS_ALERT":
		reason = "earbuds"
	case "USB_ALERT":
		reason = "usb"
	}
	if ev.EventType == "PERSON_ALERT" {
		reason = "multiple_persons"
		var p struct {
			Reason string `json:"reason"`
		}
		if json.Unmarshal(ev.Payload, &p) == nil && (p.Reason == "unknown_person" || p.Reason == "camera_blocked") {
			reason = p.Reason
		}
	}
	_, err := r.pool.Exec(ctx, `
		INSERT INTO screen_guard_locks (event_id, employee_id, machine_id, locked_at, capture_prob, reason)
		VALUES ($1::uuid, $2, $3, $4, $5, $6)
		ON CONFLICT (event_id) DO NOTHING`,
		ev.ID, ev.EmployeeID, ev.MachineID, ev.OccurredAt, ev.CaptureProb, reason)
	if err != nil {
		return err
	}
	// The PC was offline when it locked and was already unlocked with a phone code before this alert
	// could be uploaded (migration 135): the lock arrives as unlocked, with the real time.
	_, err = r.pool.Exec(ctx, `
		UPDATE screen_guard_locks l SET unlocked_at = c.used_at, unlocked_by = c.issued_by,
			unlock_note = 'Unlocked with a phone code (the PC had no network).',
			delivered_at = c.used_at, applied_at = c.used_at
		FROM offline_unlock_codes c
		WHERE l.event_id = $1::uuid AND c.event_id = l.event_id AND c.used_at IS NOT NULL AND l.unlocked_at IS NULL`, ev.ID)
	return err
}

// GetLockByEvent returns the lock created by that alert, or nil when it has not been uploaded yet.
func (r *ScreenGuardRepo) GetLockByEvent(ctx context.Context, eventID string) (*ScreenGuardLock, error) {
	l, err := scanScreenGuardLock(r.pool.QueryRow(ctx, `SELECT `+screenGuardLockCols+screenGuardLockFrom+
		` WHERE l.event_id = $1::uuid`, eventID))
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	return l, err
}

// ListLocks returns locks newest first; activeOnly limits to still-locked PCs.
// ScreenGuardLockFilter narrows GET /screen-guard/locks. Cursor = (locked_at, id) of the last row seen.
type ScreenGuardLockFilter struct {
	ActiveOnly bool
	EmployeeID string
	From, To   *time.Time
	Cursor     *time.Time
	CursorID   int64
	Limit      int
}

// ListLocks returns locks newest first (active only, or the full history with a date range + cursor).
func (r *ScreenGuardRepo) ListLocks(ctx context.Context, f ScreenGuardLockFilter) ([]ScreenGuardLock, error) {
	limit := f.Limit
	if limit <= 0 || limit > 200 {
		limit = 50
	}
	where := "1=1"
	args := []any{}
	if f.ActiveOnly {
		// Still locked, plus unlocks of the last 24 h the PC has not received yet: the admin must
		// see that an unlock is still on its way.
		where += ` AND (l.unlocked_at IS NULL
			OR (l.delivered_at IS NULL AND l.unlocked_at > NOW() - INTERVAL '24 hours'))`
	}
	if f.EmployeeID != "" {
		args = append(args, f.EmployeeID)
		where += fmt.Sprintf(" AND l.employee_id = $%d", len(args))
	}
	if f.From != nil {
		args = append(args, *f.From)
		where += fmt.Sprintf(" AND l.locked_at >= $%d", len(args))
	}
	if f.To != nil {
		args = append(args, *f.To)
		where += fmt.Sprintf(" AND l.locked_at <= $%d", len(args))
	}
	if f.Cursor != nil {
		args = append(args, *f.Cursor, f.CursorID)
		where += fmt.Sprintf(" AND (l.locked_at, l.id) < ($%d, $%d)", len(args)-1, len(args))
	}
	args = append(args, limit)
	rows, err := r.pool.Query(ctx, `SELECT `+screenGuardLockCols+screenGuardLockFrom+` WHERE `+where+
		fmt.Sprintf(` ORDER BY l.locked_at DESC, l.id DESC LIMIT $%d`, len(args)), args...)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := []ScreenGuardLock{}
	for rows.Next() {
		l, err := scanScreenGuardLock(rows)
		if err != nil {
			return nil, err
		}
		out = append(out, *l)
	}
	return out, rows.Err()
}

// TouchLockPoll: the PC asked for this lock's state just now. When the lock is already unlocked the
// answer it gets IS the unlock, so that moment is the delivery time (kept from the first time).
func (r *ScreenGuardRepo) TouchLockPoll(ctx context.Context, eventID string) error {
	_, err := r.pool.Exec(ctx, `
		UPDATE screen_guard_locks SET last_poll_at = NOW(),
			delivered_at = CASE WHEN unlocked_at IS NOT NULL THEN COALESCE(delivered_at, NOW()) ELSE delivered_at END
		WHERE event_id = $1::uuid`, eventID)
	return err
}

// AckLockUnlocked: the PC confirms it removed the lock screen. Only for a lock that IS unlocked and
// belongs to that employee. Returns false when nothing matched.
func (r *ScreenGuardRepo) AckLockUnlocked(ctx context.Context, eventID, employeeID string) (bool, error) {
	tag, err := r.pool.Exec(ctx, `
		UPDATE screen_guard_locks SET applied_at = COALESCE(applied_at, NOW()),
			delivered_at = COALESCE(delivered_at, NOW()), last_poll_at = NOW()
		WHERE event_id = $1::uuid AND employee_id = $2 AND unlocked_at IS NOT NULL`, eventID, employeeID)
	if err != nil {
		return false, err
	}
	return tag.RowsAffected() > 0, nil
}

// UnlockAll unlocks every still-locked PC (optionally one employee's) with the same admin + note.
// Returns how many locks were opened.
func (r *ScreenGuardRepo) UnlockAll(ctx context.Context, employeeID, userID, note string) (int64, error) {
	tag, err := r.pool.Exec(ctx, `
		UPDATE screen_guard_locks SET unlocked_at = NOW(), unlocked_by = $2, unlock_note = $3
		WHERE unlocked_at IS NULL AND ($1 = '' OR employee_id = $1)`, employeeID, userID, note)
	if err != nil {
		return 0, err
	}
	return tag.RowsAffected(), nil
}

// Unlock marks a lock unlocked by an admin (no-op when already unlocked). Returns false if not found.
func (r *ScreenGuardRepo) Unlock(ctx context.Context, id int64, userID, note string) (bool, error) {
	tag, err := r.pool.Exec(ctx, `
		UPDATE screen_guard_locks SET unlocked_at = COALESCE(unlocked_at, NOW()),
			unlocked_by = CASE WHEN unlocked_at IS NULL THEN $2 ELSE unlocked_by END,
			unlock_note = CASE WHEN unlocked_at IS NULL THEN $3 ELSE unlock_note END
		WHERE id = $1`, id, userID, note)
	if err != nil {
		return false, err
	}
	return tag.RowsAffected() > 0, nil
}

// MirrorToAlertInbox copies a ScreenGuard alert (phone at the screen, more than one person,
// unknown person, camera covered) into dlp_alerts with the SAME id, so every alert shows in one
// inbox (web "All alerts", bell, pop-ups). Images stay in screen_guard_events and are fetched by
// that id. Idempotent (ON CONFLICT DO NOTHING).
func (r *ScreenGuardRepo) MirrorToAlertInbox(ctx context.Context, ev *ScreenGuardEvent, alertType, severity, action, note string) error {
	_, err := r.pool.Exec(ctx, `
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		VALUES ($1::uuid, $2, $3, $4, $5, $6, $7, 'open', $8)
		ON CONFLICT (id) DO NOTHING`,
		ev.ID, ev.EmployeeID, ev.MachineID, alertType, severity, action, ev.OccurredAt, note)
	return err
}
