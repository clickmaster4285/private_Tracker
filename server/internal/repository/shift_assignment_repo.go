package repository

import (
	"context"
	"errors"
	"fmt"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
)

// ShiftAssignmentRecord is one extra shift (employee_shift_assignments) joined with its shift,
// PC and the names the web shows.
type ShiftAssignmentRecord struct {
	ID                   string
	EmployeeID           string
	EmployeeName         string
	ShiftID              int
	ShiftName            string
	StartTime            string // HH:MM:SS
	EndTime              string
	WorkingDays          string
	Timezone             string
	GraceMinutes         int
	MachineUUID          string
	MachineName          string
	StartDate            time.Time
	EndDate              *time.Time
	ReplacesEmployeeID   string
	ReplacesEmployeeName string
	Reason               string
	CreatedBy            string
	CreatedAt            time.Time
}

const shiftAssignmentSelect = `
	SELECT a.id::text, a.employee_id, COALESCE(e.name, ''),
	       s.id, s.name, s.start_time::TEXT, s.end_time::TEXT, s.working_days, s.timezone, s.grace_minutes,
	       a.machine_uuid::text, COALESCE(NULLIF(m.hostname, ''), m.machine_id, ''),
	       a.start_date, a.end_date,
	       COALESCE(a.replaces_employee_id, ''), COALESCE(r.name, ''),
	       a.reason, a.created_by, a.created_at
	FROM employee_shift_assignments a
	JOIN shifts s ON s.id = a.shift_id
	JOIN machines m ON m.id = a.machine_uuid
	LEFT JOIN employees e ON e.employee_id = a.employee_id
	LEFT JOIN employees r ON r.employee_id = a.replaces_employee_id
`

func scanShiftAssignments(rows pgx.Rows) ([]ShiftAssignmentRecord, error) {
	defer rows.Close()
	out := make([]ShiftAssignmentRecord, 0)
	for rows.Next() {
		var a ShiftAssignmentRecord
		if err := rows.Scan(&a.ID, &a.EmployeeID, &a.EmployeeName,
			&a.ShiftID, &a.ShiftName, &a.StartTime, &a.EndTime, &a.WorkingDays, &a.Timezone, &a.GraceMinutes,
			&a.MachineUUID, &a.MachineName, &a.StartDate, &a.EndDate,
			&a.ReplacesEmployeeID, &a.ReplacesEmployeeName,
			&a.Reason, &a.CreatedBy, &a.CreatedAt); err != nil {
			return nil, fmt.Errorf("scan shift assignment: %w", err)
		}
		out = append(out, a)
	}
	return out, rows.Err()
}

// ListShiftAssignmentsTouching returns live assignments overlapping [from, to] where the employee
// works the shift OR is the one being replaced.
func (r *TimeAttendanceRepo) ListShiftAssignmentsTouching(ctx context.Context, employeeID string, from, to time.Time) ([]ShiftAssignmentRecord, error) {
	rows, err := r.pool.Query(ctx, shiftAssignmentSelect+`
		WHERE a.deleted_at IS NULL
		  AND (a.employee_id = $1 OR a.replaces_employee_id = $1)
		  AND a.start_date <= $3::DATE AND (a.end_date IS NULL OR a.end_date >= $2::DATE)
		ORDER BY a.start_date, s.start_time`, employeeID, from, to)
	if err != nil {
		return nil, fmt.Errorf("list shift assignments: %w", err)
	}
	return scanShiftAssignments(rows)
}

// ListShiftAssignmentsOnMachine returns live assignments on one PC overlapping [from, to]
// (to = nil → open-ended).
func (r *TimeAttendanceRepo) ListShiftAssignmentsOnMachine(ctx context.Context, machineUUID string, from time.Time, to *time.Time) ([]ShiftAssignmentRecord, error) {
	rows, err := r.pool.Query(ctx, shiftAssignmentSelect+`
		WHERE a.deleted_at IS NULL AND a.machine_uuid = $1::uuid
		  AND ($3::DATE IS NULL OR a.start_date <= $3::DATE)
		  AND (a.end_date IS NULL OR a.end_date >= $2::DATE)`, machineUUID, from, to)
	if err != nil {
		return nil, fmt.Errorf("list machine shift assignments: %w", err)
	}
	return scanShiftAssignments(rows)
}

func (r *TimeAttendanceRepo) GetShiftAssignment(ctx context.Context, id string) (*ShiftAssignmentRecord, error) {
	rows, err := r.pool.Query(ctx, shiftAssignmentSelect+` WHERE a.id = $1::uuid AND a.deleted_at IS NULL`, id)
	if err != nil {
		return nil, fmt.Errorf("get shift assignment: %w", err)
	}
	list, err := scanShiftAssignments(rows)
	if err != nil || len(list) == 0 {
		return nil, err
	}
	return &list[0], nil
}

type NewShiftAssignment struct {
	EmployeeID         string
	ShiftID            int
	MachineUUID        string
	StartDate          time.Time
	EndDate            *time.Time
	ReplacesEmployeeID string
	Reason             string
	CreatedBy          string
}

func (r *TimeAttendanceRepo) CreateShiftAssignment(ctx context.Context, n NewShiftAssignment) (string, error) {
	var id string
	var replaces any
	if n.ReplacesEmployeeID != "" {
		replaces = n.ReplacesEmployeeID
	}
	err := r.pool.QueryRow(ctx, `
		INSERT INTO employee_shift_assignments
		    (employee_id, shift_id, machine_uuid, start_date, end_date, replaces_employee_id, reason, created_by)
		VALUES ($1, $2, $3::uuid, $4::DATE, $5::DATE, $6, $7, $8)
		RETURNING id::text`,
		n.EmployeeID, n.ShiftID, n.MachineUUID, n.StartDate, n.EndDate, replaces, n.Reason, n.CreatedBy).Scan(&id)
	if err != nil {
		return "", fmt.Errorf("create shift assignment: %w", err)
	}
	return id, nil
}

// DeleteShiftAssignment soft-deletes; returns false when nothing matched.
func (r *TimeAttendanceRepo) DeleteShiftAssignment(ctx context.Context, id string) (bool, error) {
	tag, err := r.pool.Exec(ctx, `UPDATE employee_shift_assignments SET deleted_at = NOW()
		WHERE id = $1::uuid AND deleted_at IS NULL`, id)
	if err != nil {
		return false, fmt.Errorf("delete shift assignment: %w", err)
	}
	return tag.RowsAffected() > 0, nil
}

// ShiftRef is a shift's timing (for overlap checks).
type ShiftRef struct {
	ID          int
	Name        string
	StartTime   string
	EndTime     string
	WorkingDays string
	Timezone    string
}

func (r *TimeAttendanceRepo) GetShiftRef(ctx context.Context, id int) (*ShiftRef, error) {
	var s ShiftRef
	err := r.pool.QueryRow(ctx, `SELECT id, name, start_time::TEXT, end_time::TEXT, working_days, timezone
		FROM shifts WHERE id = $1 AND deleted_at IS NULL`, id).
		Scan(&s.ID, &s.Name, &s.StartTime, &s.EndTime, &s.WorkingDays, &s.Timezone)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, fmt.Errorf("get shift: %w", err)
	}
	return &s, nil
}

// MachinePerson is an employee assigned to a PC with their main shift (0 = none).
type MachinePerson struct {
	EmployeeID  string
	Name        string
	MainShiftID int
}

// EmployeesOnMachine lists employees with a live assignment (not removed/failed) on the PC.
func (r *TimeAttendanceRepo) EmployeesOnMachine(ctx context.Context, machineUUID string) ([]MachinePerson, error) {
	return EmployeesOnMachine(ctx, r.pool, machineUUID)
}

func EmployeesOnMachine(ctx context.Context, pool *pgxpool.Pool, machineUUID string) ([]MachinePerson, error) {
	rows, err := pool.Query(ctx, `
		SELECT a.employee_id, COALESCE(e.name, ''), COALESCE(e.shift_id, 0)
		FROM machine_assignments a
		JOIN employees e ON e.employee_id = a.employee_id AND e.deleted_at IS NULL
		WHERE a.machine_uuid = $1::uuid AND a.status NOT IN ('removed', 'removing', 'failed')`, machineUUID)
	if err != nil {
		return nil, fmt.Errorf("employees on machine: %w", err)
	}
	defer rows.Close()
	out := make([]MachinePerson, 0)
	for rows.Next() {
		var p MachinePerson
		if err := rows.Scan(&p.EmployeeID, &p.Name, &p.MainShiftID); err != nil {
			return nil, err
		}
		out = append(out, p)
	}
	return out, rows.Err()
}

// MainShiftPCConflict: the same main shift must not be held by two employees on the same PC.
// Returns a readable conflict ("PC-01: Fahad already has this shift") or "" when none.
// machineUUID limits the check to one PC ("" = every PC the employee is assigned to).
func MainShiftPCConflict(ctx context.Context, pool *pgxpool.Pool, employeeID string, shiftID int, machineUUID string) (string, error) {
	if shiftID <= 0 {
		return "", nil
	}
	var pc, other string
	err := pool.QueryRow(ctx, `
		SELECT COALESCE(NULLIF(m.hostname, ''), m.machine_id), COALESCE(e2.name, a2.employee_id)
		FROM machine_assignments a1
		JOIN machine_assignments a2 ON a2.machine_uuid = a1.machine_uuid AND a2.employee_id <> a1.employee_id
		JOIN employees e2 ON e2.employee_id = a2.employee_id AND e2.deleted_at IS NULL AND e2.shift_id = $2
		JOIN machines m ON m.id = a1.machine_uuid
		WHERE a1.employee_id = $1
		  AND a1.status NOT IN ('removed', 'removing', 'failed')
		  AND a2.status NOT IN ('removed', 'removing', 'failed')
		  AND ($3 = '' OR a1.machine_uuid = $3::uuid)
		LIMIT 1`, employeeID, shiftID, machineUUID).Scan(&pc, &other)
	if errors.Is(err, pgx.ErrNoRows) {
		return "", nil
	}
	if err != nil {
		return "", fmt.Errorf("check shift on PC: %w", err)
	}
	return fmt.Sprintf("%s already has this shift on PC %s — one shift per PC. Pick another shift, or assign it as a replacement.", other, pc), nil
}

// MainShiftPCConflictForNewMember: a new employee is being assigned to a PC — is their main
// shift already held by someone on that PC?
func MainShiftPCConflictForNewMember(ctx context.Context, pool *pgxpool.Pool, employeeID, machineUUID string) (string, error) {
	var shiftID int
	err := pool.QueryRow(ctx, `SELECT COALESCE(shift_id, 0) FROM employees WHERE employee_id = $1 AND deleted_at IS NULL`, employeeID).Scan(&shiftID)
	if err != nil || shiftID == 0 {
		return "", nil
	}
	var pc, other, shiftName string
	err = pool.QueryRow(ctx, `
		SELECT COALESCE(NULLIF(m.hostname, ''), m.machine_id), COALESCE(e.name, a.employee_id), s.name
		FROM machine_assignments a
		JOIN employees e ON e.employee_id = a.employee_id AND e.deleted_at IS NULL AND e.shift_id = $2
		JOIN shifts s ON s.id = $2
		JOIN machines m ON m.id = a.machine_uuid
		WHERE a.machine_uuid = $3::uuid AND a.employee_id <> $1
		  AND a.status NOT IN ('removed', 'removing', 'failed')
		LIMIT 1`, employeeID, shiftID, machineUUID).Scan(&pc, &other, &shiftName)
	if errors.Is(err, pgx.ErrNoRows) {
		return "", nil
	}
	if err != nil {
		return "", fmt.Errorf("check shift on PC: %w", err)
	}
	return fmt.Sprintf("%s already has the %s shift on PC %s — the same shift cannot be on one PC twice. Change one employee's shift first.", other, shiftName, pc), nil
}

// EmployeePC is one PC an employee is assigned to.
type EmployeePC struct {
	MachineUUID string
	Name        string
}

// MachinesOfEmployee lists every PC the employee has a live assignment on (same status rule as
// EmployeesOnMachine), oldest assignment first.
func (r *TimeAttendanceRepo) MachinesOfEmployee(ctx context.Context, employeeID string) ([]EmployeePC, error) {
	rows, err := r.pool.Query(ctx, `
		SELECT a.machine_uuid::text, COALESCE(NULLIF(m.hostname, ''), m.machine_id, '')
		FROM machine_assignments a
		JOIN machines m ON m.id = a.machine_uuid
		WHERE a.employee_id = $1 AND a.status NOT IN ('removed', 'removing', 'failed')
		ORDER BY a.created_at, a.machine_uuid`, employeeID)
	if err != nil {
		return nil, fmt.Errorf("machines of employee: %w", err)
	}
	defer rows.Close()
	out := make([]EmployeePC, 0)
	seen := map[string]bool{}
	for rows.Next() {
		var pc EmployeePC
		if err := rows.Scan(&pc.MachineUUID, &pc.Name); err != nil {
			return nil, err
		}
		if !seen[pc.MachineUUID] {
			seen[pc.MachineUUID] = true
			out = append(out, pc)
		}
	}
	return out, rows.Err()
}
