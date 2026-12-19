package repository

import (
	"context"
	"fmt"
	"strings"
	"time"

	"github.com/jackc/pgx/v5/pgxpool"
)

// AuditEntry is one admin action to record (migration 132).
type AuditEntry struct {
	UserID    string
	SessionID string
	IP        string
	UserAgent string
	Category  string
	Action    string
	Method    string
	Route     string
	Path      string
	Target    string
	Status    int
	Result    string
	LatencyMS int
}

// AuditRow is one line of the Audit Log page: an admin action or a sign-in event.
type AuditRow struct {
	Source    string    `json:"source"` // "action" | "login"
	ID        int64     `json:"id"`
	CreatedAt time.Time `json:"createdAt"`
	UserID    string    `json:"userId"`
	ActorName string    `json:"actorName"`
	Email     string    `json:"email"`
	IPAddress string    `json:"ipAddress"`
	UserAgent string    `json:"userAgent"`
	Category  string    `json:"category"`
	Action    string    `json:"action"`
	Method    string    `json:"method"`
	Route     string    `json:"route"`
	Path      string    `json:"path"`
	Target    string    `json:"target"`
	Status    int       `json:"status"`
	Result    string    `json:"result"`
	Detail    string    `json:"detail"`
}

// AuditFilter narrows the Audit Log list. Zero values mean "no filter".
type AuditFilter struct {
	From     *time.Time
	To       *time.Time
	Category string // "auth" selects sign-in events
	Action   string
	Result   string // success | failure
	Search   string // actor, email, IP, path, target
}

type AuditRepo struct {
	pool *pgxpool.Pool
}

func NewAuditRepo(pool *pgxpool.Pool) *AuditRepo {
	return &AuditRepo{pool: pool}
}

// Insert writes one admin action. The actor's email and name are copied from users at
// write time, so the row stays readable after the account is renamed or removed. A
// user id that is not a console user (no row in users) writes nothing.
func (r *AuditRepo) Insert(ctx context.Context, e AuditEntry) error {
	_, err := r.pool.Exec(ctx, `
		INSERT INTO audit_log (user_id, actor_email, actor_name, session_id, ip_address, user_agent,
		                       category, action, method, route, path, target, status, result, latency_ms)
		SELECT u.id, u.email, u.name, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13
		FROM users u WHERE u.id = $1::uuid`,
		e.UserID, e.SessionID, e.IP, e.UserAgent, e.Category, e.Action, e.Method, e.Route,
		e.Path, e.Target, e.Status, e.Result, e.LatencyMS)
	return err
}

// loginResultSQL maps auth_login_events.result to success / failure.
const loginResultSQL = `CASE WHEN e.result IN ('bad_password','bad_code','locked','blocked_network','unknown_user','suspended')
	THEN 'failure' ELSE 'success' END`

// List returns admin actions and sign-in events together, newest first.
func (r *AuditRepo) List(ctx context.Context, f AuditFilter, page, perPage int) ([]AuditRow, int, error) {
	union := `
		SELECT 'action' AS source, a.id, a.created_at, COALESCE(a.user_id::text, '') AS user_id,
		       a.actor_name, a.actor_email AS email, a.ip_address, a.user_agent, a.category, a.action,
		       a.method, a.route, a.path, a.target, a.status, a.result, '' AS detail
		FROM audit_log a
		UNION ALL
		SELECT 'login', e.id, e.created_at, COALESCE(e.user_id::text, ''),
		       COALESCE(u.name, ''), e.email, e.ip_address, e.user_agent, 'auth',
		       CASE WHEN e.result LIKE 'ok%' OR e.result IN ('bad_password','bad_code','locked','blocked_network','unknown_user','suspended')
		            THEN 'login' ELSE e.result END,
		       'POST', '/api/v1/auth/login', '', '', 0, ` + loginResultSQL + `, e.result
		FROM auth_login_events e LEFT JOIN users u ON u.id = e.user_id`

	where := []string{"TRUE"}
	args := []interface{}{}
	add := func(cond string, v interface{}) {
		args = append(args, v)
		where = append(where, fmt.Sprintf(cond, len(args)))
	}
	if f.From != nil {
		add("t.created_at >= $%d", *f.From)
	}
	if f.To != nil {
		add("t.created_at < $%d", *f.To)
	}
	if f.Category != "" {
		add("t.category = $%d", f.Category)
	}
	if f.Action != "" {
		add("t.action = $%d", f.Action)
	}
	if f.Result != "" {
		add("t.result = $%d", f.Result)
	}
	if s := strings.TrimSpace(f.Search); s != "" {
		args = append(args, "%"+strings.ToLower(s)+"%")
		n := len(args)
		where = append(where, fmt.Sprintf(`(LOWER(t.actor_name) LIKE $%[1]d OR LOWER(t.email) LIKE $%[1]d
			OR t.ip_address LIKE $%[1]d OR LOWER(t.path) LIKE $%[1]d OR LOWER(t.target) LIKE $%[1]d
			OR LOWER(t.detail) LIKE $%[1]d)`, n))
	}
	from := ` FROM (` + union + `) t WHERE ` + strings.Join(where, " AND ")

	var total int
	if err := r.pool.QueryRow(ctx, `SELECT COUNT(*)`+from, args...).Scan(&total); err != nil {
		return nil, 0, fmt.Errorf("count audit log: %w", err)
	}
	q := `SELECT t.source, t.id, t.created_at, t.user_id, t.actor_name, t.email, t.ip_address, t.user_agent,
	             t.category, t.action, t.method, t.route, t.path, t.target, t.status, t.result, t.detail` + from +
		` ORDER BY t.created_at DESC, t.id DESC`
	if perPage > 0 {
		q += fmt.Sprintf(` LIMIT %d OFFSET %d`, perPage, (page-1)*perPage)
	}
	rows, err := r.pool.Query(ctx, q, args...)
	if err != nil {
		return nil, 0, fmt.Errorf("list audit log: %w", err)
	}
	defer rows.Close()
	out := []AuditRow{}
	for rows.Next() {
		var a AuditRow
		if err := rows.Scan(&a.Source, &a.ID, &a.CreatedAt, &a.UserID, &a.ActorName, &a.Email, &a.IPAddress,
			&a.UserAgent, &a.Category, &a.Action, &a.Method, &a.Route, &a.Path, &a.Target, &a.Status,
			&a.Result, &a.Detail); err != nil {
			return nil, 0, err
		}
		out = append(out, a)
	}
	return out, total, rows.Err()
}

// Categories lists the categories that appear in the log (for the filter dropdown).
func (r *AuditRepo) Categories(ctx context.Context) ([]string, error) {
	rows, err := r.pool.Query(ctx, `SELECT DISTINCT category FROM audit_log WHERE category <> '' ORDER BY 1`)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := []string{"auth"}
	for rows.Next() {
		var s string
		if err := rows.Scan(&s); err != nil {
			return nil, err
		}
		if s != "auth" {
			out = append(out, s)
		}
	}
	return out, rows.Err()
}
