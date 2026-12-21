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

// WebSessionRepo persists web-dashboard browser sessions (migration 097).
type WebSessionRepo struct {
	pool *pgxpool.Pool
}

func NewWebSessionRepo(pool *pgxpool.Pool) *WebSessionRepo {
	return &WebSessionRepo{pool: pool}
}

// WebSessionState is what the per-request check needs: the session joined with its user.
type WebSessionState struct {
	UserID      string
	UserStatus  string
	UserDeleted bool
	Revoked     bool
	ExpiresAt   time.Time
	// CreatedAt = sign-in time; LastActiveAt = last time a person used the console in this
	// session (migration 129). Both drive the automatic sign-out.
	CreatedAt    time.Time
	LastActiveAt time.Time
}

// WebSessionRow is one live session for the Active Sessions list.
type WebSessionRow struct {
	ID           string
	UserID       string
	UserName     string
	UserEmail    string
	RoleName     string
	IsSystemRole bool
	IPAddress    string
	UserAgent    string
	CreatedAt    time.Time
	LastSeenAt   time.Time
	ExpiresAt    time.Time
}

// WebSessionListParams filters the Active Sessions list.
type WebSessionListParams struct {
	Search  string
	UserID  string
	OnlyIDs []string // non-nil = restrict to these ids ("online now"); empty slice = no rows
	Page    int
	PerPage int
}

// Create inserts a new session and returns its id.
func (r *WebSessionRepo) Create(ctx context.Context, userID, ip, userAgent string, expiresAt time.Time, twoFactor bool) (string, error) {
	var id string
	err := r.pool.QueryRow(ctx,
		`INSERT INTO web_sessions (user_id, ip_address, user_agent, expires_at, two_factor)
		 VALUES ($1, $2, $3, $4, $5) RETURNING id`,
		userID, ip, userAgent, expiresAt, twoFactor).Scan(&id)
	if err != nil {
		return "", fmt.Errorf("insert web session: %w", err)
	}
	return id, nil
}

// State returns the session joined with its user, or nil when the session does not exist.
func (r *WebSessionRepo) State(ctx context.Context, sessionID string) (*WebSessionState, error) {
	var s WebSessionState
	var status *string
	var deletedAt, revokedAt *time.Time
	err := r.pool.QueryRow(ctx,
		`SELECT s.user_id, u.status, u.deleted_at, s.revoked_at, s.expires_at, s.created_at, s.last_active_at
		   FROM web_sessions s
		   JOIN users u ON u.id = s.user_id
		  WHERE s.id = $1`, sessionID).
		Scan(&s.UserID, &status, &deletedAt, &revokedAt, &s.ExpiresAt, &s.CreatedAt, &s.LastActiveAt)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, fmt.Errorf("load web session: %w", err)
	}
	if status != nil {
		s.UserStatus = *status
	}
	s.UserDeleted = deletedAt != nil
	s.Revoked = revokedAt != nil
	return &s, nil
}

// Extend pushes the session expiry forward on refresh and records the latest IP.
func (r *WebSessionRepo) Extend(ctx context.Context, sessionID, ip string, expiresAt time.Time) error {
	_, err := r.pool.Exec(ctx,
		`UPDATE web_sessions
		    SET expires_at = $2, last_seen_at = NOW(),
		        ip_address = CASE WHEN $3 = '' THEN ip_address ELSE $3 END
		  WHERE id = $1 AND revoked_at IS NULL`,
		sessionID, expiresAt, ip)
	if err != nil {
		return fmt.Errorf("extend web session: %w", err)
	}
	return nil
}

// TouchActive records that a person used the console in this session just now.
func (r *WebSessionRepo) TouchActive(ctx context.Context, sessionID string) error {
	_, err := r.pool.Exec(ctx,
		`UPDATE web_sessions SET last_active_at = NOW(), last_seen_at = NOW()
		  WHERE id = $1 AND revoked_at IS NULL`, sessionID)
	return err
}

// TouchLastSeen stamps the last request.
func (r *WebSessionRepo) TouchLastSeen(ctx context.Context, sessionID string) error {
	_, err := r.pool.Exec(ctx,
		`UPDATE web_sessions SET last_seen_at = NOW() WHERE id = $1 AND revoked_at IS NULL`, sessionID)
	return err
}

// Revoke ends one session and its refresh tokens. Returns the owner user id, or "" when
// no live session matched.
func (r *WebSessionRepo) Revoke(ctx context.Context, sessionID, revokedBy, reason string) (string, error) {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return "", fmt.Errorf("begin tx: %w", err)
	}
	defer tx.Rollback(ctx)

	var userID string
	err = tx.QueryRow(ctx,
		`UPDATE web_sessions
		    SET revoked_at = NOW(), revoked_by = NULLIF($2, '')::uuid, revoke_reason = $3
		  WHERE id = $1 AND revoked_at IS NULL
		  RETURNING user_id`, sessionID, revokedBy, reason).Scan(&userID)
	if errors.Is(err, pgx.ErrNoRows) {
		return "", nil
	}
	if err != nil {
		return "", fmt.Errorf("revoke web session: %w", err)
	}
	if _, err := tx.Exec(ctx,
		`UPDATE refresh_tokens SET revoked_at = NOW()
		  WHERE session_id = $1 AND revoked_at IS NULL`, sessionID); err != nil {
		return "", fmt.Errorf("revoke session refresh tokens: %w", err)
	}
	if err := tx.Commit(ctx); err != nil {
		return "", fmt.Errorf("commit: %w", err)
	}
	return userID, nil
}

// RevokeAllForUser ends every live session of a user except exceptID ("" = none) and
// returns the revoked session ids.
func (r *WebSessionRepo) RevokeAllForUser(ctx context.Context, userID, exceptID, revokedBy, reason string) ([]string, error) {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return nil, fmt.Errorf("begin tx: %w", err)
	}
	defer tx.Rollback(ctx)

	rows, err := tx.Query(ctx,
		`UPDATE web_sessions
		    SET revoked_at = NOW(), revoked_by = NULLIF($3, '')::uuid, revoke_reason = $4
		  WHERE user_id = $1 AND revoked_at IS NULL
		    AND ($2 = '' OR id <> NULLIF($2, '')::uuid)
		  RETURNING id`, userID, exceptID, revokedBy, reason)
	if err != nil {
		return nil, fmt.Errorf("revoke user sessions: %w", err)
	}
	var ids []string
	for rows.Next() {
		var id string
		if err := rows.Scan(&id); err != nil {
			rows.Close()
			return nil, err
		}
		ids = append(ids, id)
	}
	rows.Close()
	if err := rows.Err(); err != nil {
		return nil, err
	}
	if len(ids) > 0 {
		if _, err := tx.Exec(ctx,
			`UPDATE refresh_tokens SET revoked_at = NOW()
			  WHERE session_id = ANY($1::uuid[]) AND revoked_at IS NULL`, ids); err != nil {
			return nil, fmt.Errorf("revoke user refresh tokens: %w", err)
		}
	}
	if err := tx.Commit(ctx); err != nil {
		return nil, fmt.Errorf("commit: %w", err)
	}
	return ids, nil
}

// PruneToCap keeps only the newest keepLatest live sessions of a user and revokes the rest
// (and their refresh tokens), returning the revoked ids. Called right after a login so one
// account can never pile up unbounded sessions (e.g. a script that logs in and never logs out).
func (r *WebSessionRepo) PruneToCap(ctx context.Context, userID string, keepLatest int, revokedBy, reason string) ([]string, error) {
	if keepLatest < 1 {
		keepLatest = 1
	}
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return nil, fmt.Errorf("begin tx: %w", err)
	}
	defer tx.Rollback(ctx)

	rows, err := tx.Query(ctx,
		`UPDATE web_sessions
		    SET revoked_at = NOW(), revoked_by = NULLIF($3, '')::uuid, revoke_reason = $4
		  WHERE user_id = $1 AND revoked_at IS NULL AND expires_at > NOW()
		    AND id NOT IN (
		        SELECT id FROM web_sessions
		         WHERE user_id = $1 AND revoked_at IS NULL AND expires_at > NOW()
		         ORDER BY created_at DESC
		         LIMIT $2)
		  RETURNING id`, userID, keepLatest, revokedBy, reason)
	if err != nil {
		return nil, fmt.Errorf("prune user sessions: %w", err)
	}
	var ids []string
	for rows.Next() {
		var id string
		if err := rows.Scan(&id); err != nil {
			rows.Close()
			return nil, err
		}
		ids = append(ids, id)
	}
	rows.Close()
	if err := rows.Err(); err != nil {
		return nil, err
	}
	if len(ids) > 0 {
		if _, err := tx.Exec(ctx,
			`UPDATE refresh_tokens SET revoked_at = NOW()
			  WHERE session_id = ANY($1::uuid[]) AND revoked_at IS NULL`, ids); err != nil {
			return nil, fmt.Errorf("revoke pruned refresh tokens: %w", err)
		}
	}
	if err := tx.Commit(ctx); err != nil {
		return nil, fmt.Errorf("commit: %w", err)
	}
	return ids, nil
}

// Get returns one live session row (for permission checks before revoking).
func (r *WebSessionRepo) Get(ctx context.Context, sessionID string) (*WebSessionRow, error) {
	rows, _, err := r.list(ctx, `s.id = $1`, []interface{}{sessionID}, 1, 0)
	if err != nil {
		return nil, err
	}
	if len(rows) == 0 {
		return nil, nil
	}
	return &rows[0], nil
}

// ListLive returns live (not revoked, not expired) sessions, newest activity first.
func (r *WebSessionRepo) ListLive(ctx context.Context, p WebSessionListParams) ([]WebSessionRow, int, error) {
	if p.OnlyIDs != nil && len(p.OnlyIDs) == 0 {
		return []WebSessionRow{}, 0, nil
	}
	var conds []string
	var args []interface{}
	if s := strings.TrimSpace(p.Search); s != "" {
		args = append(args, "%"+strings.ToLower(s)+"%")
		n := len(args)
		conds = append(conds, fmt.Sprintf(
			`(LOWER(u.name) LIKE $%d OR LOWER(u.email) LIKE $%d OR s.ip_address LIKE $%d)`, n, n, n))
	}
	if p.UserID != "" {
		args = append(args, p.UserID)
		conds = append(conds, fmt.Sprintf(`s.user_id = $%d`, len(args)))
	}
	if p.OnlyIDs != nil {
		args = append(args, p.OnlyIDs)
		conds = append(conds, fmt.Sprintf(`s.id = ANY($%d::uuid[])`, len(args)))
	}
	if p.PerPage <= 0 || p.PerPage > 100 {
		p.PerPage = 25
	}
	if p.Page <= 0 {
		p.Page = 1
	}
	where := `s.revoked_at IS NULL AND s.expires_at > NOW()`
	if len(conds) > 0 {
		where += " AND " + strings.Join(conds, " AND ")
	}
	return r.list(ctx, where, args, p.PerPage, (p.Page-1)*p.PerPage)
}

func (r *WebSessionRepo) list(ctx context.Context, where string, args []interface{}, limit, offset int) ([]WebSessionRow, int, error) {
	from := ` FROM web_sessions s
	          JOIN users u ON u.id = s.user_id AND u.deleted_at IS NULL
	          LEFT JOIN roles r ON r.id = u.role_id
	         WHERE ` + where

	var total int
	if err := r.pool.QueryRow(ctx, `SELECT COUNT(*)`+from, args...).Scan(&total); err != nil {
		return nil, 0, fmt.Errorf("count web sessions: %w", err)
	}

	q := `SELECT s.id, s.user_id, u.name, u.email, COALESCE(r.name, ''), COALESCE(r.is_system, false),
	             s.ip_address, s.user_agent, s.created_at, s.last_seen_at, s.expires_at` + from +
		fmt.Sprintf(` ORDER BY s.last_seen_at DESC, s.id LIMIT %d OFFSET %d`, limit, offset)
	rows, err := r.pool.Query(ctx, q, args...)
	if err != nil {
		return nil, 0, fmt.Errorf("list web sessions: %w", err)
	}
	defer rows.Close()
	out := []WebSessionRow{}
	for rows.Next() {
		var w WebSessionRow
		if err := rows.Scan(&w.ID, &w.UserID, &w.UserName, &w.UserEmail, &w.RoleName, &w.IsSystemRole,
			&w.IPAddress, &w.UserAgent, &w.CreatedAt, &w.LastSeenAt, &w.ExpiresAt); err != nil {
			return nil, 0, err
		}
		out = append(out, w)
	}
	return out, total, rows.Err()
}
