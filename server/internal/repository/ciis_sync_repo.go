package repository

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"strconv"
	"strings"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
)

// CIISSourceSystem is the employees.source_system value for rows pulled from CIIS.
const CIISSourceSystem = "ciis"

// ciisSyncLockKey is the Postgres advisory-lock key that keeps two Go processes
// (API + cmd/worker, or two API replicas) from running the CIIS pull at the same time.
const ciisSyncLockKey int64 = 0x0C115_0001

// CIISEmployee is one person in the CIIS export (GET /api/integration/alpha/employees/).
type CIISEmployee struct {
	SourceID   string `json:"sourceId"`
	EmployeeID string `json:"employeeId"`
	Name       string `json:"name"`
	Email      string `json:"email"`
	Department string `json:"department"`
	Active     bool   `json:"active"`
}

// CIISSkip records a CIIS person that was not applied, and why.
type CIISSkip struct {
	SourceID string `json:"sourceId"`
	Name     string `json:"name"`
	Reason   string `json:"reason"`
}

// CIISSyncResult counts what one sync run changed in the Alpha database.
type CIISSyncResult struct {
	Received    int
	Created     int
	Updated     int
	Unchanged   int
	Deactivated int
	Skipped     []CIISSkip
}

// CIISSyncOptions are the per-run settings from config.CIISSyncConfig.
type CIISSyncOptions struct {
	DefaultDepartment string
	EmployeeIDPrefix  string
	EmployeeIDDigits  int  // zero-padding of the CIIS record number: 4 → CIIS-0001
	UseCIISCode       bool // true = use CIIS's own Employee ID field when it is filled in
}

// CIISSyncRepo applies the CIIS employee snapshot to Alpha's own employees table.
type CIISSyncRepo struct {
	pool *pgxpool.Pool
}

func NewCIISSyncRepo(pool *pgxpool.Pool) *CIISSyncRepo {
	return &CIISSyncRepo{pool: pool}
}

// TryLock takes the cross-process advisory lock on a dedicated connection.
// It returns ok=false when another process is already syncing. Call release when done.
func (r *CIISSyncRepo) TryLock(ctx context.Context) (release func(), ok bool, err error) {
	conn, err := r.pool.Acquire(ctx)
	if err != nil {
		return nil, false, fmt.Errorf("acquire conn: %w", err)
	}
	if err := conn.QueryRow(ctx, "SELECT pg_try_advisory_lock($1)", ciisSyncLockKey).Scan(&ok); err != nil {
		conn.Release()
		return nil, false, fmt.Errorf("advisory lock: %w", err)
	}
	if !ok {
		conn.Release()
		return nil, false, nil
	}
	return func() {
		_, _ = conn.Exec(context.Background(), "SELECT pg_advisory_unlock($1)", ciisSyncLockKey)
		conn.Release()
	}, true, nil
}

// StartRun inserts a 'running' row in ciis_sync_runs and returns its id.
func (r *CIISSyncRepo) StartRun(ctx context.Context) (int64, error) {
	var id int64
	err := r.pool.QueryRow(ctx, "INSERT INTO ciis_sync_runs (kind) VALUES ('employees') RETURNING id").Scan(&id)
	return id, err
}

// FinishRun stores the outcome of a run.
func (r *CIISSyncRepo) FinishRun(ctx context.Context, id int64, res *CIISSyncResult, runErr error) error {
	status, errText := "ok", ""
	if res == nil {
		res = &CIISSyncResult{}
	}
	if runErr != nil {
		status, errText = "failed", runErr.Error()
	} else if len(res.Skipped) > 0 {
		status = "partial"
	}
	skipped := res.Skipped
	if skipped == nil {
		skipped = []CIISSkip{}
	}
	detail, _ := json.Marshal(skipped)
	_, err := r.pool.Exec(ctx, `
		UPDATE ciis_sync_runs SET finished_at = NOW(), status = $2, received = $3, created = $4,
		       updated = $5, unchanged = $6, deactivated = $7, skipped = $8, error = $9, skipped_detail = $10
		 WHERE id = $1`,
		id, status, res.Received, res.Created, res.Updated, res.Unchanged, res.Deactivated,
		len(res.Skipped), errText, detail)
	return err
}

// ApplyEmployees makes Alpha's CIIS-sourced employees match the CIIS snapshot, in one
// transaction. Rules:
//   - match on (source_system='ciis', source_id); the Alpha employee_id is chosen once at
//     creation and never changed, because every tracking table keys on it;
//   - a new person gets CIIS's employee code when it is free and ≤ 20 chars, else
//     <prefix><CIIS row id>;
//   - an employee code or email already held by an Alpha-created employee is skipped, never
//     taken over;
//   - inactive in CIIS, or missing from the snapshot → soft-deleted in Alpha (deleted_at);
//     active again → restored;
//   - shift, tracking flags and everything Alpha owns are left alone.
func (r *CIISSyncRepo) ApplyEmployees(ctx context.Context, people []CIISEmployee, opt CIISSyncOptions) (*CIISSyncResult, error) {
	res := &CIISSyncResult{Received: len(people)}
	defaultDept := strings.TrimSpace(opt.DefaultDepartment)
	if defaultDept == "" {
		defaultDept = "Unassigned"
	}

	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return nil, fmt.Errorf("begin tx: %w", err)
	}
	defer tx.Rollback(ctx)

	deptIDs := map[string]int{}
	seen := make([]string, 0, len(people))

	for _, p := range people {
		p.SourceID = strings.TrimSpace(p.SourceID)
		p.Name = truncate(strings.TrimSpace(p.Name), 255)
		p.Email = truncate(strings.ToLower(strings.TrimSpace(p.Email)), 255)
		p.EmployeeID = strings.TrimSpace(p.EmployeeID)
		if p.SourceID == "" {
			res.Skipped = append(res.Skipped, CIISSkip{Name: p.Name, Reason: "missing CIIS id"})
			continue
		}
		seen = append(seen, p.SourceID)
		if p.Name == "" {
			res.Skipped = append(res.Skipped, CIISSkip{SourceID: p.SourceID, Reason: "missing name"})
			continue
		}

		// Each person in its own savepoint: one bad row must not abort the whole run.
		sp, err := tx.Begin(ctx)
		if err != nil {
			return nil, fmt.Errorf("savepoint: %w", err)
		}
		outcome, reason, err := applyOne(ctx, sp, p, defaultDept, opt, deptIDs)
		if err != nil {
			_ = sp.Rollback(ctx)
			res.Skipped = append(res.Skipped, CIISSkip{SourceID: p.SourceID, Name: p.Name, Reason: err.Error()})
			continue
		}
		if err := sp.Commit(ctx); err != nil {
			return nil, fmt.Errorf("release savepoint: %w", err)
		}
		switch outcome {
		case "created":
			res.Created++
		case "updated":
			res.Updated++
		case "unchanged":
			res.Unchanged++
		case "deactivated":
			res.Deactivated++
		case "skipped":
			res.Skipped = append(res.Skipped, CIISSkip{SourceID: p.SourceID, Name: p.Name, Reason: reason})
		}
	}

	// People removed from CIIS entirely. An empty snapshot is treated as a CIIS-side fault,
	// not "everyone left": it never deactivates anybody.
	if len(people) > 0 {
		tag, err := tx.Exec(ctx, `
			UPDATE employees SET deleted_at = NOW(), source_synced_at = NOW()
			 WHERE source_system = $1 AND deleted_at IS NULL AND NOT (source_id = ANY($2))`,
			CIISSourceSystem, seen)
		if err != nil {
			return nil, fmt.Errorf("deactivate removed: %w", err)
		}
		res.Deactivated += int(tag.RowsAffected())
	}

	if err := tx.Commit(ctx); err != nil {
		return nil, fmt.Errorf("commit: %w", err)
	}
	return res, nil
}

func applyOne(ctx context.Context, tx pgx.Tx, p CIISEmployee, defaultDept string, opt CIISSyncOptions, deptIDs map[string]int) (outcome, reason string, err error) {
	var (
		id         string
		empID      string
		curName    string
		curEmail   string
		curDept    int
		curDeleted bool
	)
	err = tx.QueryRow(ctx, `
		SELECT id, employee_id, name, email, department_id, deleted_at IS NOT NULL
		  FROM employees WHERE source_system = $1 AND source_id = $2`,
		CIISSourceSystem, p.SourceID,
	).Scan(&id, &empID, &curName, &curEmail, &curDept, &curDeleted)
	exists := err == nil
	if err != nil && !errors.Is(err, pgx.ErrNoRows) {
		return "", "", fmt.Errorf("find employee: %w", err)
	}

	if !p.Active {
		if !exists || curDeleted {
			return "unchanged", "", nil
		}
		if _, err := tx.Exec(ctx, "UPDATE employees SET deleted_at = NOW(), source_synced_at = NOW() WHERE id = $1", id); err != nil {
			return "", "", fmt.Errorf("deactivate: %w", err)
		}
		return "deactivated", "", nil
	}

	deptName := strings.TrimSpace(p.Department)
	if deptName == "" {
		deptName = defaultDept
	}
	deptName = truncate(deptName, 100)
	deptID, ok := deptIDs[deptName]
	if !ok {
		if deptID, err = getOrCreateDepartment(ctx, tx, deptName); err != nil {
			return "", "", err
		}
		deptIDs[deptName] = deptID
	}

	if !exists {
		empID = ""
		if opt.UseCIISCode && len(p.EmployeeID) <= 20 {
			empID = p.EmployeeID
		}
		if empID == "" {
			empID = ciisEmployeeID(opt.EmployeeIDPrefix, opt.EmployeeIDDigits, p.SourceID)
		}
		if len(empID) > 20 {
			return "skipped", "employee id longer than 20 characters", nil
		}
		var holder string
		err := tx.QueryRow(ctx, "SELECT COALESCE(source_system, 'alpha') FROM employees WHERE employee_id = $1", empID).Scan(&holder)
		if err == nil {
			return "skipped", fmt.Sprintf("employee id %s already used by an existing Alpha employee", empID), nil
		}
		if !errors.Is(err, pgx.ErrNoRows) {
			return "", "", fmt.Errorf("check employee id: %w", err)
		}
	}

	// Email may only be shared with the same person (same rule as the Excel import).
	if p.Email != "" {
		var other string
		err := tx.QueryRow(ctx,
			"SELECT employee_id FROM employees WHERE email = $1 AND deleted_at IS NULL AND employee_id <> $2 LIMIT 1",
			p.Email, empID,
		).Scan(&other)
		if err == nil {
			return "skipped", "email already used by " + other, nil
		}
		if !errors.Is(err, pgx.ErrNoRows) {
			return "", "", fmt.Errorf("check email: %w", err)
		}
	}

	if !exists {
		_, err := tx.Exec(ctx, `
			INSERT INTO employees (employee_id, name, email, department_id,
			                       tracking_enabled, tracking_status, is_online,
			                       source_system, source_id, source_synced_at)
			VALUES ($1, $2, $3, $4, true, 'untracked', false, $5, $6, NOW())`,
			empID, p.Name, p.Email, deptID, CIISSourceSystem, p.SourceID)
		if err != nil {
			if isDuplicateKeyError(err) {
				return "skipped", "duplicate employee id or email", nil
			}
			return "", "", fmt.Errorf("insert: %w", err)
		}
		return "created", "", nil
	}

	if curName == p.Name && curEmail == p.Email && curDept == deptID && !curDeleted {
		if _, err := tx.Exec(ctx, "UPDATE employees SET source_synced_at = NOW() WHERE id = $1", id); err != nil {
			return "", "", fmt.Errorf("touch: %w", err)
		}
		return "unchanged", "", nil
	}
	if _, err := tx.Exec(ctx, `
		UPDATE employees SET name = $2, email = $3, department_id = $4, deleted_at = NULL,
		       source_synced_at = NOW(), updated_at = NOW()
		 WHERE id = $1`, id, p.Name, p.Email, deptID); err != nil {
		if isDuplicateKeyError(err) {
			return "skipped", "duplicate email", nil
		}
		return "", "", fmt.Errorf("update: %w", err)
	}
	return "updated", "", nil
}

// ciisEmployeeID builds the Alpha employee ID for a CIIS person from their CIIS record
// number, zero-padded: ("CIIS-", 4, "1") → "CIIS-0001". Numbers wider than the padding are
// kept whole (CIIS-12345). A non-numeric record id is used as is.
func ciisEmployeeID(prefix string, digits int, sourceID string) string {
	n, err := strconv.ParseInt(sourceID, 10, 64)
	if err != nil || digits <= 0 {
		return prefix + sourceID
	}
	return fmt.Sprintf("%s%0*d", prefix, digits, n)
}

func truncate(s string, n int) string {
	r := []rune(s)
	if len(r) <= n {
		return s
	}
	return string(r[:n])
}

// CIISSyncStatus is what the web Employees page shows about the CIIS sync.
type CIISSyncStatus struct {
	Enabled           bool       `json:"enabled"`
	CIISEmployees     int        `json:"ciisEmployees"`
	LastRunAt         *time.Time `json:"lastRunAt"`
	LastStatus        string     `json:"lastStatus"`
	LastError         string     `json:"lastError"`
	LastCreated       int        `json:"lastCreated"`
	LastUpdated       int        `json:"lastUpdated"`
	LastDeactivated   int        `json:"lastDeactivated"`
	LastSkipped       int        `json:"lastSkipped"`
	LastSuccessfulAt  *time.Time `json:"lastSuccessfulAt"`
	LastSkippedDetail []CIISSkip `json:"lastSkippedDetail"`
}

// Status reads the latest run and the number of live CIIS-sourced employees.
func (r *CIISSyncRepo) Status(ctx context.Context) (*CIISSyncStatus, error) {
	st := &CIISSyncStatus{LastSkippedDetail: []CIISSkip{}}
	if err := r.pool.QueryRow(ctx,
		"SELECT COUNT(*) FROM employees WHERE source_system = $1 AND deleted_at IS NULL", CIISSourceSystem,
	).Scan(&st.CIISEmployees); err != nil {
		return nil, fmt.Errorf("count ciis employees: %w", err)
	}
	var detail []byte
	err := r.pool.QueryRow(ctx, `
		SELECT COALESCE(finished_at, started_at), status, error, created, updated, deactivated, skipped, skipped_detail
		  FROM ciis_sync_runs WHERE kind = 'employees' AND status <> 'running'
		 ORDER BY started_at DESC LIMIT 1`,
	).Scan(&st.LastRunAt, &st.LastStatus, &st.LastError, &st.LastCreated, &st.LastUpdated,
		&st.LastDeactivated, &st.LastSkipped, &detail)
	if err != nil && !errors.Is(err, pgx.ErrNoRows) {
		return nil, fmt.Errorf("last run: %w", err)
	}
	if len(detail) > 0 {
		_ = json.Unmarshal(detail, &st.LastSkippedDetail)
	}
	err = r.pool.QueryRow(ctx, `
		SELECT finished_at FROM ciis_sync_runs
		 WHERE kind = 'employees' AND status IN ('ok', 'partial')
		 ORDER BY started_at DESC LIMIT 1`).Scan(&st.LastSuccessfulAt)
	if err != nil && !errors.Is(err, pgx.ErrNoRows) {
		return nil, fmt.Errorf("last success: %w", err)
	}
	return st, nil
}

// CIISFaceTarget is one CIIS-sourced Alpha employee and the face profile it has now.
type CIISFaceTarget struct {
	EmployeeID      string
	SourceID        string
	Deleted         bool
	ActiveProfileID string // "" = no active profile
	ActiveSource    string // "" = enrolled in Alpha, "ciis" = imported
	ActiveRef       string // fingerprint of the CIIS entries behind the active CIIS profile
}

// ListCIISFaceTargets returns every CIIS-sourced employee with its active face profile.
func (r *CIISSyncRepo) ListCIISFaceTargets(ctx context.Context) ([]CIISFaceTarget, error) {
	rows, err := r.pool.Query(ctx, `
		SELECT e.employee_id, e.source_id, e.deleted_at IS NOT NULL,
		       COALESCE(p.id::text, ''), COALESCE(p.source_system, ''), COALESCE(p.source_ref, '')
		  FROM employees e
		  LEFT JOIN employee_face_profiles p ON p.employee_id = e.employee_id AND p.status = 'active'
		 WHERE e.source_system = $1`, CIISSourceSystem)
	if err != nil {
		return nil, fmt.Errorf("list ciis face targets: %w", err)
	}
	defer rows.Close()
	var out []CIISFaceTarget
	for rows.Next() {
		var t CIISFaceTarget
		if err := rows.Scan(&t.EmployeeID, &t.SourceID, &t.Deleted, &t.ActiveProfileID, &t.ActiveSource, &t.ActiveRef); err != nil {
			return nil, err
		}
		out = append(out, t)
	}
	return out, rows.Err()
}

// MarkProfileFromCIIS tags a freshly imported profile with its CIIS fingerprint.
func (r *CIISSyncRepo) MarkProfileFromCIIS(ctx context.Context, profileID, fingerprint string) error {
	_, err := r.pool.Exec(ctx,
		"UPDATE employee_face_profiles SET source_system = $2, source_ref = $3, updated_at = now() WHERE id = $1::uuid",
		profileID, CIISSourceSystem, fingerprint)
	return err
}

// RevokeCIISProfile revokes an active CIIS-imported profile (face removed in CIIS, or the
// person left). Alpha-enrolled profiles are never touched by this.
func (r *CIISSyncRepo) RevokeCIISProfile(ctx context.Context, profileID string) error {
	_, err := r.pool.Exec(ctx, `
		UPDATE employee_face_profiles SET status = 'revoked', revoked_at = now(), updated_at = now()
		 WHERE id = $1::uuid AND status = 'active' AND source_system = $2`, profileID, CIISSourceSystem)
	return err
}

// RecordFaceCounts adds the face step's counts to a sync run row.
func (r *CIISSyncRepo) RecordFaceCounts(ctx context.Context, runID int64, imported, revoked, failed int) error {
	_, err := r.pool.Exec(ctx,
		"UPDATE ciis_sync_runs SET faces_imported = $2, faces_revoked = $3, faces_failed = $4 WHERE id = $1",
		runID, imported, revoked, failed)
	return err
}
