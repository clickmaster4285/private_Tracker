package repository

import (
	"context"
	"errors"
	"fmt"
	"time"

	"github.com/jackc/pgx/v5"
)

// ShiftExtensionRecord is one "give extra time" grant (migration 079).
type ShiftExtensionRecord struct {
	ID            int64
	EmployeeID    string
	StartDate     time.Time
	EndDate       time.Time
	BeforeMinutes int
	AfterMinutes  int
	Reason        string
	CreatedBy     string
	CreatedAt     time.Time
	// Migration 106: the shift the grant was given to (nil = older grant / no shift that day).
	BeforeShiftID   *int
	AfterShiftID    *int
	BeforeShiftName string
	AfterShiftName  string
}

const shiftExtensionSelect = `
	SELECT x.id, x.employee_id, x.start_date, x.end_date, x.before_minutes, x.after_minutes,
	       x.reason, x.created_by, x.created_at,
	       x.before_shift_id, x.after_shift_id, COALESCE(sb.name, ''), COALESCE(sa.name, '')
	FROM shift_extensions x
	LEFT JOIN shifts sb ON sb.id = x.before_shift_id
	LEFT JOIN shifts sa ON sa.id = x.after_shift_id
`

func scanShiftExtension(row pgx.Row) (*ShiftExtensionRecord, error) {
	var r ShiftExtensionRecord
	if err := row.Scan(&r.ID, &r.EmployeeID, &r.StartDate, &r.EndDate, &r.BeforeMinutes,
		&r.AfterMinutes, &r.Reason, &r.CreatedBy, &r.CreatedAt,
		&r.BeforeShiftID, &r.AfterShiftID, &r.BeforeShiftName, &r.AfterShiftName); err != nil {
		return nil, err
	}
	return &r, nil
}

// ListShiftExtensions returns the employee's active grants that overlap [from, to] (dates).
func (r *TimeAttendanceRepo) ListShiftExtensions(ctx context.Context, employeeID string, from, to time.Time) ([]ShiftExtensionRecord, error) {
	rows, err := r.pool.Query(ctx, shiftExtensionSelect+`
		WHERE x.employee_id = $1 AND x.deleted_at IS NULL
		  AND x.end_date >= $2::DATE AND x.start_date <= $3::DATE
		ORDER BY x.start_date ASC, x.id ASC
	`, employeeID, from, to)
	if err != nil {
		return nil, fmt.Errorf("list shift extensions: %w", err)
	}
	defer rows.Close()
	out := make([]ShiftExtensionRecord, 0)
	for rows.Next() {
		rec, err := scanShiftExtension(rows)
		if err != nil {
			return nil, fmt.Errorf("scan shift extension: %w", err)
		}
		out = append(out, *rec)
	}
	return out, rows.Err()
}

// CreateShiftExtension stores a grant (with the shift it is attached to) and returns it with the
// shift names.
func (r *TimeAttendanceRepo) CreateShiftExtension(ctx context.Context, rec ShiftExtensionRecord) (*ShiftExtensionRecord, error) {
	var id int64
	err := r.pool.QueryRow(ctx, `
		INSERT INTO shift_extensions (employee_id, start_date, end_date, before_minutes, after_minutes, reason, created_by,
		                              before_shift_id, after_shift_id)
		VALUES ($1, $2::DATE, $3::DATE, $4, $5, $6, $7, $8, $9)
		RETURNING id`,
		rec.EmployeeID, rec.StartDate, rec.EndDate, rec.BeforeMinutes, rec.AfterMinutes, rec.Reason, rec.CreatedBy,
		rec.BeforeShiftID, rec.AfterShiftID).Scan(&id)
	if err != nil {
		return nil, fmt.Errorf("create shift extension: %w", err)
	}
	out, err := scanShiftExtension(r.pool.QueryRow(ctx, shiftExtensionSelect+` WHERE x.id = $1`, id))
	if err != nil {
		return nil, fmt.Errorf("read shift extension: %w", err)
	}
	return out, nil
}

// DeleteShiftExtension soft-deletes a grant; returns its employee id ("" when not found).
func (r *TimeAttendanceRepo) DeleteShiftExtension(ctx context.Context, id int64) (string, error) {
	var employeeID string
	err := r.pool.QueryRow(ctx, `
		UPDATE shift_extensions SET deleted_at = NOW()
		WHERE id = $1 AND deleted_at IS NULL
		RETURNING employee_id
	`, id).Scan(&employeeID)
	if errors.Is(err, pgx.ErrNoRows) {
		return "", nil
	}
	if err != nil {
		return "", fmt.Errorf("delete shift extension: %w", err)
	}
	return employeeID, nil
}
