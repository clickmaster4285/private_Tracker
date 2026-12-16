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

// LoginSecurityRepo persists the sign-in rules of the web console (migration 129): the
// settings row, allowed PCs, authenticator secrets, recovery codes, wrong-attempt locks
// and the sign-in log.
type LoginSecurityRepo struct {
	pool *pgxpool.Pool
}

func NewLoginSecurityRepo(pool *pgxpool.Pool) *LoginSecurityRepo {
	return &LoginSecurityRepo{pool: pool}
}

// AllowedNetwork is one PC or network that may sign in while "console only" is on.
type AllowedNetwork struct {
	Network string `json:"network"`
	Label   string `json:"label"`
}

// LoginSecuritySettings is the single settings row plus the allowed list.
type LoginSecuritySettings struct {
	RequireTwoFactor bool
	IdleMinutes      int
	MaxSessionHours  int
	ConsoleOnly      bool
	MaxFailedLogins  int
	LockoutMinutes   int
	Networks         []AllowedNetwork
	UpdatedAt        time.Time
}

func (r *LoginSecurityRepo) GetSettings(ctx context.Context) (*LoginSecuritySettings, error) {
	s := &LoginSecuritySettings{Networks: []AllowedNetwork{}}
	err := r.pool.QueryRow(ctx,
		`SELECT require_2fa, idle_minutes, max_session_hours, console_only,
		        max_failed_logins, lockout_minutes, updated_at
		   FROM auth_security_settings WHERE id`).
		Scan(&s.RequireTwoFactor, &s.IdleMinutes, &s.MaxSessionHours, &s.ConsoleOnly,
			&s.MaxFailedLogins, &s.LockoutMinutes, &s.UpdatedAt)
	if err != nil {
		return nil, fmt.Errorf("load login security settings: %w", err)
	}
	rows, err := r.pool.Query(ctx, `SELECT network, label FROM auth_allowed_networks ORDER BY created_at, network`)
	if err != nil {
		return nil, fmt.Errorf("load allowed networks: %w", err)
	}
	defer rows.Close()
	for rows.Next() {
		var n AllowedNetwork
		if err := rows.Scan(&n.Network, &n.Label); err != nil {
			return nil, err
		}
		s.Networks = append(s.Networks, n)
	}
	return s, rows.Err()
}

// SaveSettings writes the settings row and replaces the allowed list in one transaction.
func (r *LoginSecurityRepo) SaveSettings(ctx context.Context, s *LoginSecuritySettings, updatedBy string) error {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return err
	}
	defer tx.Rollback(ctx)
	if _, err := tx.Exec(ctx,
		`UPDATE auth_security_settings
		    SET require_2fa = $1, idle_minutes = $2, max_session_hours = $3, console_only = $4,
		        max_failed_logins = $5, lockout_minutes = $6, updated_at = NOW(),
		        updated_by = NULLIF($7, '')::uuid
		  WHERE id`,
		s.RequireTwoFactor, s.IdleMinutes, s.MaxSessionHours, s.ConsoleOnly,
		s.MaxFailedLogins, s.LockoutMinutes, updatedBy); err != nil {
		return fmt.Errorf("save login security settings: %w", err)
	}
	keep := make([]string, 0, len(s.Networks))
	for _, n := range s.Networks {
		keep = append(keep, n.Network)
		if _, err := tx.Exec(ctx,
			`INSERT INTO auth_allowed_networks (network, label) VALUES ($1, $2)
			 ON CONFLICT (network) DO UPDATE SET label = EXCLUDED.label`, n.Network, n.Label); err != nil {
			return fmt.Errorf("save allowed network: %w", err)
		}
	}
	if _, err := tx.Exec(ctx, `DELETE FROM auth_allowed_networks WHERE NOT (network = ANY($1::text[]))`, keep); err != nil {
		return fmt.Errorf("prune allowed networks: %w", err)
	}
	return tx.Commit(ctx)
}

// ── Second factor ───────────────────────────────────────────────────────────

// TwoFactorRow is a user's sealed authenticator secret.
type TwoFactorRow struct {
	SecretEnc   []byte
	SecretNonce []byte
	LastStep    int64
	EnabledAt   time.Time
}

// GetTwoFactor returns nil when the user has no second factor.
func (r *LoginSecurityRepo) GetTwoFactor(ctx context.Context, userID string) (*TwoFactorRow, error) {
	var t TwoFactorRow
	err := r.pool.QueryRow(ctx,
		`SELECT secret_enc, secret_nonce, last_step, enabled_at FROM user_two_factor WHERE user_id = $1`, userID).
		Scan(&t.SecretEnc, &t.SecretNonce, &t.LastStep, &t.EnabledAt)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, fmt.Errorf("load second factor: %w", err)
	}
	return &t, nil
}

// EnableTwoFactor stores the secret and a fresh set of recovery codes.
func (r *LoginSecurityRepo) EnableTwoFactor(ctx context.Context, userID string, enc, nonce []byte, step int64, codeHashes []string) error {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return err
	}
	defer tx.Rollback(ctx)
	if _, err := tx.Exec(ctx,
		`INSERT INTO user_two_factor (user_id, secret_enc, secret_nonce, last_step) VALUES ($1, $2, $3, $4)
		 ON CONFLICT (user_id) DO UPDATE
		    SET secret_enc = EXCLUDED.secret_enc, secret_nonce = EXCLUDED.secret_nonce,
		        last_step = EXCLUDED.last_step, enabled_at = NOW()`, userID, enc, nonce, step); err != nil {
		return fmt.Errorf("store second factor: %w", err)
	}
	if err := replaceRecoveryCodes(ctx, tx, userID, codeHashes); err != nil {
		return err
	}
	return tx.Commit(ctx)
}

func replaceRecoveryCodes(ctx context.Context, tx pgx.Tx, userID string, hashes []string) error {
	if _, err := tx.Exec(ctx, `DELETE FROM user_recovery_codes WHERE user_id = $1`, userID); err != nil {
		return fmt.Errorf("clear recovery codes: %w", err)
	}
	for _, h := range hashes {
		if _, err := tx.Exec(ctx, `INSERT INTO user_recovery_codes (user_id, code_hash) VALUES ($1, $2)`, userID, h); err != nil {
			return fmt.Errorf("store recovery code: %w", err)
		}
	}
	return nil
}

// ReplaceRecoveryCodes swaps every recovery code of a user.
func (r *LoginSecurityRepo) ReplaceRecoveryCodes(ctx context.Context, userID string, hashes []string) error {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return err
	}
	defer tx.Rollback(ctx)
	if err := replaceRecoveryCodes(ctx, tx, userID, hashes); err != nil {
		return err
	}
	return tx.Commit(ctx)
}

// AdvanceStep records a used code step. False = that step (or a later one) was already
// used, so the code is a replay and must be refused. One statement: two requests with the
// same code cannot both win.
func (r *LoginSecurityRepo) AdvanceStep(ctx context.Context, userID string, step int64) (bool, error) {
	tag, err := r.pool.Exec(ctx,
		`UPDATE user_two_factor SET last_step = $2 WHERE user_id = $1 AND last_step < $2`, userID, step)
	if err != nil {
		return false, fmt.Errorf("advance code step: %w", err)
	}
	return tag.RowsAffected() == 1, nil
}

// UseRecoveryCode spends one recovery code; false = unknown or already used.
func (r *LoginSecurityRepo) UseRecoveryCode(ctx context.Context, userID, hash string) (bool, error) {
	tag, err := r.pool.Exec(ctx,
		`UPDATE user_recovery_codes SET used_at = NOW()
		  WHERE user_id = $1 AND code_hash = $2 AND used_at IS NULL`, userID, hash)
	if err != nil {
		return false, fmt.Errorf("use recovery code: %w", err)
	}
	return tag.RowsAffected() == 1, nil
}

func (r *LoginSecurityRepo) RecoveryCodesLeft(ctx context.Context, userID string) (int, error) {
	var n int
	err := r.pool.QueryRow(ctx,
		`SELECT COUNT(*) FROM user_recovery_codes WHERE user_id = $1 AND used_at IS NULL`, userID).Scan(&n)
	return n, err
}

// DisableTwoFactor removes the secret and the recovery codes; false = there was none.
func (r *LoginSecurityRepo) DisableTwoFactor(ctx context.Context, userID string) (bool, error) {
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return false, err
	}
	defer tx.Rollback(ctx)
	tag, err := tx.Exec(ctx, `DELETE FROM user_two_factor WHERE user_id = $1`, userID)
	if err != nil {
		return false, fmt.Errorf("remove second factor: %w", err)
	}
	if _, err := tx.Exec(ctx, `DELETE FROM user_recovery_codes WHERE user_id = $1`, userID); err != nil {
		return false, fmt.Errorf("remove recovery codes: %w", err)
	}
	return tag.RowsAffected() == 1, tx.Commit(ctx)
}

// UserIDByEmail finds a live user by e-mail ("" when none).
func (r *LoginSecurityRepo) UserIDByEmail(ctx context.Context, email string) (string, error) {
	var id string
	err := r.pool.QueryRow(ctx,
		`SELECT id::text FROM users WHERE LOWER(email) = LOWER($1) AND deleted_at IS NULL`, strings.TrimSpace(email)).Scan(&id)
	if errors.Is(err, pgx.ErrNoRows) {
		return "", nil
	}
	return id, err
}

// ── Wrong attempts ──────────────────────────────────────────────────────────

// LockedUntil returns the end of a running lock (nil = not locked).
func (r *LoginSecurityRepo) LockedUntil(ctx context.Context, userID string) (*time.Time, error) {
	var t *time.Time
	err := r.pool.QueryRow(ctx,
		`SELECT locked_until FROM users WHERE id = $1 AND locked_until > NOW()`, userID).Scan(&t)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	return t, err
}

// RegisterFailure counts one wrong password / code. When the count reaches max the account
// is locked for lockMinutes and the counter starts again. max 0 = never lock.
func (r *LoginSecurityRepo) RegisterFailure(ctx context.Context, userID string, max, lockMinutes int) (*time.Time, error) {
	if max <= 0 {
		return nil, nil
	}
	var t *time.Time
	err := r.pool.QueryRow(ctx,
		`UPDATE users
		    SET failed_logins = CASE WHEN failed_logins + 1 >= $2 THEN 0 ELSE failed_logins + 1 END,
		        locked_until  = CASE WHEN failed_logins + 1 >= $2
		                             THEN NOW() + make_interval(mins => $3) ELSE locked_until END
		  WHERE id = $1
		  RETURNING CASE WHEN locked_until > NOW() THEN locked_until END`, userID, max, lockMinutes).Scan(&t)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	return t, err
}

// ClearFailures resets the counter and any lock (good sign-in, or an admin's "Unlock").
func (r *LoginSecurityRepo) ClearFailures(ctx context.Context, userID string) error {
	_, err := r.pool.Exec(ctx,
		`UPDATE users SET failed_logins = 0, locked_until = NULL
		  WHERE id = $1 AND (failed_logins <> 0 OR locked_until IS NOT NULL)`, userID)
	return err
}

// ── Sign-in log ─────────────────────────────────────────────────────────────

// LoginEvent is one line of the sign-in log.
type LoginEvent struct {
	ID        int64     `json:"id"`
	UserID    string    `json:"userId"`
	UserName  string    `json:"userName"`
	Email     string    `json:"email"`
	IPAddress string    `json:"ipAddress"`
	UserAgent string    `json:"userAgent"`
	Result    string    `json:"result"`
	Detail    string    `json:"detail"`
	CreatedAt time.Time `json:"createdAt"`
}

func (r *LoginSecurityRepo) AddEvent(ctx context.Context, userID, email, ip, userAgent, result, detail string) error {
	if len(userAgent) > 400 {
		userAgent = userAgent[:400]
	}
	if len(email) > 255 {
		email = email[:255]
	}
	_, err := r.pool.Exec(ctx,
		`INSERT INTO auth_login_events (user_id, email, ip_address, user_agent, result, detail)
		 VALUES (NULLIF($1, '')::uuid, $2, $3, $4, $5, $6)`, userID, email, ip, userAgent, result, detail)
	return err
}

// ListEvents returns the log, newest first. failedOnly keeps refused attempts only.
func (r *LoginSecurityRepo) ListEvents(ctx context.Context, search string, failedOnly bool, page, perPage int) ([]LoginEvent, int, error) {
	where := `TRUE`
	args := []interface{}{}
	if s := strings.TrimSpace(search); s != "" {
		args = append(args, "%"+strings.ToLower(s)+"%")
		where += ` AND (LOWER(e.email) LIKE $1 OR e.ip_address LIKE $1 OR LOWER(COALESCE(u.name, '')) LIKE $1)`
	}
	if failedOnly {
		where += ` AND e.result IN ('bad_password', 'bad_code', 'locked', 'blocked_network', 'unknown_user', 'suspended')`
	}
	from := ` FROM auth_login_events e LEFT JOIN users u ON u.id = e.user_id WHERE ` + where
	var total int
	if err := r.pool.QueryRow(ctx, `SELECT COUNT(*)`+from, args...).Scan(&total); err != nil {
		return nil, 0, fmt.Errorf("count login events: %w", err)
	}
	rows, err := r.pool.Query(ctx,
		`SELECT e.id, COALESCE(e.user_id::text, ''), COALESCE(u.name, ''), e.email, e.ip_address,
		        e.user_agent, e.result, e.detail, e.created_at`+from+
			fmt.Sprintf(` ORDER BY e.created_at DESC, e.id DESC LIMIT %d OFFSET %d`, perPage, (page-1)*perPage), args...)
	if err != nil {
		return nil, 0, fmt.Errorf("list login events: %w", err)
	}
	defer rows.Close()
	out := []LoginEvent{}
	for rows.Next() {
		var e LoginEvent
		if err := rows.Scan(&e.ID, &e.UserID, &e.UserName, &e.Email, &e.IPAddress, &e.UserAgent, &e.Result, &e.Detail, &e.CreatedAt); err != nil {
			return nil, 0, err
		}
		out = append(out, e)
	}
	return out, total, rows.Err()
}

// PruneEvents deletes log lines older than keepDays.
func (r *LoginSecurityRepo) PruneEvents(ctx context.Context, keepDays int) (int64, error) {
	tag, err := r.pool.Exec(ctx,
		`DELETE FROM auth_login_events WHERE created_at < NOW() - make_interval(days => $1)`, keepDays)
	return tag.RowsAffected(), err
}

// ── Accounts overview ───────────────────────────────────────────────────────

// LoginAccount is one console account with its sign-in protection.
type LoginAccount struct {
	ID               string     `json:"id"`
	Name             string     `json:"name"`
	Email            string     `json:"email"`
	RoleName         string     `json:"roleName"`
	IsAdmin          bool       `json:"isAdmin"`
	Status           string     `json:"status"`
	TwoFactorEnabled bool       `json:"twoFactorEnabled"`
	TwoFactorSince   *time.Time `json:"twoFactorSince"`
	LockedUntil      *time.Time `json:"lockedUntil"`
	LastSignInAt     *time.Time `json:"lastSignInAt"`
}

// ListAccounts returns console accounts; withTwoFactor = total accounts that have a second factor.
func (r *LoginSecurityRepo) ListAccounts(ctx context.Context, search string, page, perPage int) (rowsOut []LoginAccount, total, withTwoFactor int, err error) {
	where := `u.deleted_at IS NULL`
	args := []interface{}{}
	if s := strings.TrimSpace(search); s != "" {
		args = append(args, "%"+strings.ToLower(s)+"%")
		where += ` AND (LOWER(u.name) LIKE $1 OR LOWER(u.email) LIKE $1)`
	}
	if err = r.pool.QueryRow(ctx, `SELECT COUNT(*) FROM users u WHERE `+where, args...).Scan(&total); err != nil {
		return nil, 0, 0, fmt.Errorf("count accounts: %w", err)
	}
	if err = r.pool.QueryRow(ctx,
		`SELECT COUNT(*) FROM users u JOIN user_two_factor t ON t.user_id = u.id WHERE u.deleted_at IS NULL`).Scan(&withTwoFactor); err != nil {
		return nil, 0, 0, fmt.Errorf("count second factors: %w", err)
	}
	rows, err := r.pool.Query(ctx,
		`SELECT u.id::text, u.name, u.email, COALESCE(r.name, ''), COALESCE(r.is_system, FALSE), u.status,
		        t.user_id IS NOT NULL, t.enabled_at,
		        CASE WHEN u.locked_until > NOW() THEN u.locked_until END,
		        (SELECT MAX(s.created_at) FROM web_sessions s WHERE s.user_id = u.id)
		   FROM users u
		   LEFT JOIN roles r ON r.id = u.role_id
		   LEFT JOIN user_two_factor t ON t.user_id = u.id
		  WHERE `+where+fmt.Sprintf(` ORDER BY u.name, u.id LIMIT %d OFFSET %d`, perPage, (page-1)*perPage), args...)
	if err != nil {
		return nil, 0, 0, fmt.Errorf("list accounts: %w", err)
	}
	defer rows.Close()
	rowsOut = []LoginAccount{}
	for rows.Next() {
		var a LoginAccount
		if err = rows.Scan(&a.ID, &a.Name, &a.Email, &a.RoleName, &a.IsAdmin, &a.Status,
			&a.TwoFactorEnabled, &a.TwoFactorSince, &a.LockedUntil, &a.LastSignInAt); err != nil {
			return nil, 0, 0, err
		}
		rowsOut = append(rowsOut, a)
	}
	return rowsOut, total, withTwoFactor, rows.Err()
}
