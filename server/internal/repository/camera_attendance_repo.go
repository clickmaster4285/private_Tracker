package repository

import (
	"context"
	"errors"
	"fmt"
	"strings"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
)

// CameraAttendanceRepo stores camera_worker detections (migration 086) and reads the
// enrolled face templates the worker matches against.
type CameraAttendanceRepo struct {
	pool *pgxpool.Pool
}

func NewCameraAttendanceRepo(pool *pgxpool.Pool) *CameraAttendanceRepo {
	return &CameraAttendanceRepo{pool: pool}
}

// CameraAttendanceEvent is one camera detection of one employee.
type CameraAttendanceEvent struct {
	ID              string
	EmployeeID      string
	EmployeeName    string
	CameraID        *int64
	CameraName      string
	SiteName        string
	DetectedAt      time.Time
	WorkDate        time.Time
	Score           float64
	FacePx          int
	SnapshotRelPath string
	SnapshotBytes   int
	CreatedAt       time.Time
}

// CameraAttendanceDayRow is one employee's camera attendance for one work date.
type CameraAttendanceDayRow struct {
	EmployeeID      string
	EmployeeName    string
	Department      string
	FirstSeenAt     *time.Time
	LastSeenAt      *time.Time
	Detections      int
	BestScore       float64
	FirstEventID    string
	FirstCameraName string
	FirstHasSnap    bool
	HasFace         bool
	HasShift        bool
}

// CameraTemplateRow is one decrypted-later embedding of an active face profile.
type CameraTemplateRow struct {
	EmployeeID   string
	EmployeeName string
	Ciphertext   []byte
	Nonce        []byte
}

func (r *CameraAttendanceRepo) InsertEvent(ctx context.Context, e CameraAttendanceEvent) error {
	_, err := r.pool.Exec(ctx, `
		INSERT INTO camera_attendance_events (
			id, employee_id, camera_id, camera_name, site_name, detected_at, work_date,
			score, face_px, snapshot_rel_path, snapshot_bytes)
		VALUES ($1::uuid, $2, $3, $4, $5, $6, $7::date, $8, $9, $10, $11)
		ON CONFLICT (id) DO NOTHING`,
		e.ID, e.EmployeeID, e.CameraID, e.CameraName, e.SiteName, e.DetectedAt,
		e.WorkDate.Format("2006-01-02"), e.Score, e.FacePx, e.SnapshotRelPath, e.SnapshotBytes)
	if err != nil {
		return fmt.Errorf("insert camera_attendance_event: %w", err)
	}
	return nil
}

// LastDetectionAt is the newest detection of employee on camera (nil = none).
func (r *CameraAttendanceRepo) LastDetectionAt(ctx context.Context, employeeID string, cameraID int64) (*time.Time, error) {
	var t *time.Time
	err := r.pool.QueryRow(ctx, `
		SELECT MAX(detected_at) FROM camera_attendance_events
		WHERE employee_id = $1 AND camera_id = $2`, employeeID, cameraID).Scan(&t)
	if err != nil {
		return nil, fmt.Errorf("last camera detection: %w", err)
	}
	return t, nil
}

// FirstInWindow returns the first detection of employee with detected_at in [from, to).
func (r *CameraAttendanceRepo) FirstInWindow(ctx context.Context, employeeID string, from, to time.Time) (*CameraAttendanceEvent, error) {
	row := r.pool.QueryRow(ctx, `
		SELECT id::text, employee_id, camera_id, camera_name, site_name, detected_at, work_date,
		       score, face_px, snapshot_rel_path, snapshot_bytes, created_at
		FROM camera_attendance_events
		WHERE employee_id = $1 AND detected_at >= $2 AND detected_at < $3
		ORDER BY detected_at ASC LIMIT 1`, employeeID, from, to)
	e, err := scanCameraEvent(row, false)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	return e, err
}

func scanCameraEvent(row pgx.Row, withName bool) (*CameraAttendanceEvent, error) {
	var e CameraAttendanceEvent
	dest := []any{&e.ID, &e.EmployeeID, &e.CameraID, &e.CameraName, &e.SiteName, &e.DetectedAt, &e.WorkDate,
		&e.Score, &e.FacePx, &e.SnapshotRelPath, &e.SnapshotBytes, &e.CreatedAt}
	if withName {
		dest = append(dest, &e.EmployeeName)
	}
	if err := row.Scan(dest...); err != nil {
		return nil, err
	}
	return &e, nil
}

func (r *CameraAttendanceRepo) GetEvent(ctx context.Context, id string) (*CameraAttendanceEvent, error) {
	row := r.pool.QueryRow(ctx, `
		SELECT c.id::text, c.employee_id, c.camera_id, c.camera_name, c.site_name, c.detected_at, c.work_date,
		       c.score, c.face_px, c.snapshot_rel_path, c.snapshot_bytes, c.created_at, COALESCE(e.name, '')
		FROM camera_attendance_events c
		LEFT JOIN employees e ON e.employee_id = c.employee_id
		WHERE c.id = $1::uuid`, id)
	e, err := scanCameraEvent(row, true)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, fmt.Errorf("get camera_attendance_event: %w", err)
	}
	return e, nil
}

// CameraEventFilter narrows the detections list.
type CameraEventFilter struct {
	EmployeeID string
	WorkDate   *time.Time
	CameraID   int64
	Limit      int
	Offset     int
}

func (r *CameraAttendanceRepo) ListEvents(ctx context.Context, f CameraEventFilter) ([]CameraAttendanceEvent, int, error) {
	where := []string{"1=1"}
	args := []any{}
	add := func(cond string, v any) {
		args = append(args, v)
		where = append(where, fmt.Sprintf(cond, len(args)))
	}
	if f.EmployeeID != "" {
		add("c.employee_id = $%d", f.EmployeeID)
	}
	if f.WorkDate != nil {
		add("c.work_date = $%d::date", f.WorkDate.Format("2006-01-02"))
	}
	if f.CameraID > 0 {
		add("c.camera_id = $%d", f.CameraID)
	}
	cond := " WHERE " + strings.Join(where, " AND ")
	var total int
	if err := r.pool.QueryRow(ctx, `SELECT COUNT(*) FROM camera_attendance_events c`+cond, args...).Scan(&total); err != nil {
		return nil, 0, fmt.Errorf("count camera_attendance_events: %w", err)
	}
	args = append(args, f.Limit, f.Offset)
	rows, err := r.pool.Query(ctx, `
		SELECT c.id::text, c.employee_id, c.camera_id, c.camera_name, c.site_name, c.detected_at, c.work_date,
		       c.score, c.face_px, c.snapshot_rel_path, c.snapshot_bytes, c.created_at, COALESCE(e.name, '')
		FROM camera_attendance_events c
		LEFT JOIN employees e ON e.employee_id = c.employee_id`+cond+
		fmt.Sprintf(" ORDER BY c.detected_at DESC LIMIT $%d OFFSET $%d", len(args)-1, len(args)), args...)
	if err != nil {
		return nil, 0, fmt.Errorf("list camera_attendance_events: %w", err)
	}
	defer rows.Close()
	out := []CameraAttendanceEvent{}
	for rows.Next() {
		e, err := scanCameraEvent(rows, true)
		if err != nil {
			return nil, 0, fmt.Errorf("scan camera_attendance_event: %w", err)
		}
		out = append(out, *e)
	}
	return out, total, rows.Err()
}

// CameraDayFilter narrows the per-employee day list.
type CameraDayFilter struct {
	WorkDate time.Time
	Search   string
	Status   string // "" | present | absent
	Limit    int
	Offset   int
}

const cameraDayFrom = `
	FROM employees e
	LEFT JOIN departments d ON d.id = e.department_id
	LEFT JOIN (
		SELECT employee_id, MIN(detected_at) AS first_seen, MAX(detected_at) AS last_seen,
		       COUNT(*) AS n, MAX(score) AS best
		FROM camera_attendance_events
		WHERE work_date = $1::date
		GROUP BY employee_id
	) ev ON ev.employee_id = e.employee_id`

func cameraDayWhere(f CameraDayFilter) (string, []any) {
	args := []any{f.WorkDate.Format("2006-01-02")}
	where := []string{"e.deleted_at IS NULL"}
	if s := strings.TrimSpace(f.Search); s != "" {
		args = append(args, "%"+strings.ToLower(s)+"%")
		i := len(args)
		where = append(where, fmt.Sprintf("(LOWER(e.name) LIKE $%d OR LOWER(e.employee_id) LIKE $%d OR LOWER(COALESCE(d.name,'')) LIKE $%d)", i, i, i))
	}
	switch f.Status {
	case "present":
		where = append(where, "ev.employee_id IS NOT NULL")
	case "absent":
		where = append(where, "ev.employee_id IS NULL")
	}
	return " WHERE " + strings.Join(where, " AND "), args
}

// ListDay returns one row per employee (seen or not) for a work date, seen first.
func (r *CameraAttendanceRepo) ListDay(ctx context.Context, f CameraDayFilter) ([]CameraAttendanceDayRow, int, error) {
	cond, args := cameraDayWhere(f)
	var total int
	if err := r.pool.QueryRow(ctx, `SELECT COUNT(*)`+cameraDayFrom+cond, args...).Scan(&total); err != nil {
		return nil, 0, fmt.Errorf("count camera attendance day: %w", err)
	}
	args = append(args, f.Limit, f.Offset)
	rows, err := r.pool.Query(ctx, `
		SELECT e.employee_id, e.name, COALESCE(d.name, ''), ev.first_seen, ev.last_seen,
		       COALESCE(ev.n, 0), COALESCE(ev.best, 0),
		       COALESCE(fe.id::text, ''), COALESCE(fe.camera_name, ''), COALESCE(fe.snapshot_rel_path, '') <> '',
		       EXISTS (SELECT 1 FROM employee_face_profiles p WHERE p.employee_id = e.employee_id AND p.status = 'active'),
		       e.shift_id IS NOT NULL`+cameraDayFrom+`
		LEFT JOIN LATERAL (
			SELECT c.id, c.camera_name, c.snapshot_rel_path FROM camera_attendance_events c
			WHERE c.employee_id = e.employee_id AND c.work_date = $1::date
			ORDER BY c.detected_at ASC LIMIT 1
		) fe ON TRUE`+cond+
		fmt.Sprintf(` ORDER BY (ev.first_seen IS NULL), ev.first_seen, LOWER(e.name) LIMIT $%d OFFSET $%d`, len(args)-1, len(args)),
		args...)
	if err != nil {
		return nil, 0, fmt.Errorf("list camera attendance day: %w", err)
	}
	defer rows.Close()
	out := []CameraAttendanceDayRow{}
	for rows.Next() {
		var d CameraAttendanceDayRow
		if err := rows.Scan(&d.EmployeeID, &d.EmployeeName, &d.Department, &d.FirstSeenAt, &d.LastSeenAt,
			&d.Detections, &d.BestScore, &d.FirstEventID, &d.FirstCameraName, &d.FirstHasSnap,
			&d.HasFace, &d.HasShift); err != nil {
			return nil, 0, fmt.Errorf("scan camera attendance day: %w", err)
		}
		out = append(out, d)
	}
	return out, total, rows.Err()
}

// DayCounts returns (employees, seen, notEnrolled) for a work date.
func (r *CameraAttendanceRepo) DayCounts(ctx context.Context, workDate time.Time) (total, seen, noFace, detections int, err error) {
	err = r.pool.QueryRow(ctx, `
		SELECT COUNT(*),
		       COUNT(*) FILTER (WHERE EXISTS (SELECT 1 FROM camera_attendance_events c
		                                      WHERE c.employee_id = e.employee_id AND c.work_date = $1::date)),
		       COUNT(*) FILTER (WHERE NOT EXISTS (SELECT 1 FROM employee_face_profiles p
		                                          WHERE p.employee_id = e.employee_id AND p.status = 'active')),
		       (SELECT COUNT(*) FROM camera_attendance_events WHERE work_date = $1::date)
		FROM employees e WHERE e.deleted_at IS NULL`, workDate.Format("2006-01-02")).Scan(&total, &seen, &noFace, &detections)
	if err != nil {
		err = fmt.Errorf("camera attendance counts: %w", err)
	}
	return
}

// HasActiveFace reports whether the employee has an active (enrolled) face profile.
func (r *CameraAttendanceRepo) HasActiveFace(ctx context.Context, employeeID string) (bool, error) {
	var ok bool
	err := r.pool.QueryRow(ctx, `SELECT EXISTS (SELECT 1 FROM employee_face_profiles
		WHERE employee_id = $1 AND status = 'active')`, employeeID).Scan(&ok)
	return ok, err
}

// TemplatesFingerprint changes whenever any active profile (or its embeddings) changes.
func (r *CameraAttendanceRepo) TemplatesFingerprint(ctx context.Context) (string, error) {
	var fp string
	err := r.pool.QueryRow(ctx, `
		SELECT COALESCE(md5(string_agg(p.id::text || ':' || p.updated_at::text || ':' ||
		       (SELECT COUNT(*) FROM employee_face_embeddings x WHERE x.profile_id = p.id)::text, ',' ORDER BY p.id)), 'none')
		FROM employee_face_profiles p
		JOIN employees e ON e.employee_id = p.employee_id AND e.deleted_at IS NULL
		WHERE p.status = 'active'`).Scan(&fp)
	if err != nil {
		return "", fmt.Errorf("templates fingerprint: %w", err)
	}
	return fp, nil
}

// ListActiveTemplates returns every embedding of every active profile of a live employee.
func (r *CameraAttendanceRepo) ListActiveTemplates(ctx context.Context) ([]CameraTemplateRow, error) {
	rows, err := r.pool.Query(ctx, `
		SELECT x.employee_id, e.name, x.embedding_ciphertext, x.embedding_nonce
		FROM employee_face_embeddings x
		JOIN employee_face_profiles p ON p.id = x.profile_id AND p.status = 'active'
		JOIN employees e ON e.employee_id = x.employee_id AND e.deleted_at IS NULL
		ORDER BY x.employee_id, x.created_at`)
	if err != nil {
		return nil, fmt.Errorf("list active templates: %w", err)
	}
	defer rows.Close()
	out := []CameraTemplateRow{}
	for rows.Next() {
		var t CameraTemplateRow
		if err := rows.Scan(&t.EmployeeID, &t.EmployeeName, &t.Ciphertext, &t.Nonce); err != nil {
			return nil, fmt.Errorf("scan template: %w", err)
		}
		out = append(out, t)
	}
	return out, rows.Err()
}
