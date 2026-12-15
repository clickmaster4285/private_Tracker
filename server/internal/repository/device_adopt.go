package repository

import (
	"context"
	"errors"
	"fmt"
	"regexp"

	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/jackc/pgx/v5"
)

var deviceTokenRe = regexp.MustCompile(`^dev_tok_[0-9a-f]{64}$`)

// LooksLikeDeviceToken reports whether s has the exact shape of a tracker device token.
func LooksLikeDeviceToken(s string) bool { return deviceTokenRe.MatchString(s) }

// AdoptUnknownDeviceToken registers a tracker sign-in the server has no record of.
//
// Why: a tracker keeps its sign-in in the Windows profile (%LocalAppData%), which survives an
// uninstall. After a reinstall (or when the PC was moved to another server / database) the
// tracker still presents that old device token, every upload gets 401, and the PC cannot heal
// itself: the face lock and the ScreenGuard lock both need the server.
//
// The token is adopted only when ALL of this holds:
//   - remoteIP (the TCP peer, never a forwarded header) is the address of exactly one
//     registered PC that reported in during the last 2 minutes;
//   - that PC has exactly one employee assigned on the web with a ready Windows account;
//   - that employee has no live tracker sign-in on that PC.
//
// Anything else returns (nil, nil) and the caller answers 401 as before. Once adopted the
// employee has a live sign-in there, so a second unknown token from the same PC is refused.
func (r *DeviceRepo) AdoptUnknownDeviceToken(ctx context.Context, tokenHash, remoteIP, clientVersion, platform string) (*models.EmployeeDevice, error) {
	if tokenHash == "" || remoteIP == "" {
		return nil, nil
	}
	tx, err := r.pool.Begin(ctx)
	if err != nil {
		return nil, fmt.Errorf("begin tx: %w", err)
	}
	defer tx.Rollback(ctx)

	// One statement finds the single (PC, employee) pair or nothing. FOR UPDATE on the PC row
	// makes two simultaneous requests with the same token adopt once.
	var machineUUID, regMachineID, hostname, employeeID, sid, user string
	err = tx.QueryRow(ctx, `
		WITH pc AS (
			SELECT id, machine_id, hostname FROM machines
			WHERE status = 'active' AND last_seen_at > NOW() - INTERVAL '2 minutes'
			  AND $1 = ANY(string_to_array(replace(ip_addresses, ' ', ''), ','))
		), one_pc AS (
			SELECT * FROM pc WHERE (SELECT COUNT(*) FROM pc) = 1
		), asg AS (
			SELECT a.employee_id, a.windows_sid, a.windows_user
			FROM machine_assignments a JOIN one_pc p ON p.id = a.machine_uuid
			WHERE a.status = 'created'
		)
		SELECT p.id::text, p.machine_id, p.hostname, a.employee_id, a.windows_sid, a.windows_user
		FROM one_pc p JOIN asg a ON TRUE
		WHERE (SELECT COUNT(*) FROM asg) = 1
		  AND NOT EXISTS (
			SELECT 1 FROM employee_devices d
			WHERE d.employee_id = a.employee_id AND d.revoked_at IS NULL
			  AND lower(d.device_name) = lower(p.hostname))`,
		remoteIP).Scan(&machineUUID, &regMachineID, &hostname, &employeeID, &sid, &user)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, fmt.Errorf("find PC for unknown device token: %w", err)
	}
	if _, err := tx.Exec(ctx, `SELECT 1 FROM machines WHERE id = $1::uuid FOR UPDATE`, machineUUID); err != nil {
		return nil, fmt.Errorf("lock PC: %w", err)
	}
	if platform == "" {
		platform = "windows"
	}
	if clientVersion == "" {
		clientVersion = "unknown"
	}
	if len(platform) > 50 {
		platform = platform[:50]
	}
	if len(clientVersion) > 50 {
		clientVersion = clientVersion[:50]
	}

	// The PC's registration id is the device id: the tracker's own id is not known here, and
	// the service's alerts already carry the registration id.
	if _, err := tx.Exec(ctx, `
		UPDATE employee_devices SET revoked_at = NOW()
		WHERE employee_id = $1 AND machine_id = $2 AND revoked_at IS NULL`, employeeID, regMachineID); err != nil {
		return nil, fmt.Errorf("revoke older sign-in: %w", err)
	}
	var d models.EmployeeDevice
	err = tx.QueryRow(ctx, `
		INSERT INTO employee_devices (employee_id, machine_id, platform, client_version, device_name,
		                              token_hash, is_active_device, windows_sid, windows_user)
		VALUES ($1, $2, $3, $4, $5, $6, TRUE, $7, $8)
		ON CONFLICT (token_hash) DO NOTHING
		RETURNING id, employee_id, machine_id, platform, client_version, device_name,
		          token_hash, created_at, last_seen_at, expires_at, revoked_at, is_active_device, remove_at`,
		employeeID, regMachineID, platform, clientVersion, hostname, tokenHash, sid, user,
	).Scan(&d.ID, &d.EmployeeID, &d.MachineID, &d.Platform, &d.ClientVersion, &d.DeviceName,
		&d.TokenHash, &d.CreatedAt, &d.LastSeenAt, &d.ExpiresAt, &d.RevokedAt, &d.IsActiveDevice, &d.RemoveAt)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil, nil // another request stored this token first; the next request finds it
	}
	if err != nil {
		return nil, fmt.Errorf("insert adopted device: %w", err)
	}
	if _, err := tx.Exec(ctx, `
		INSERT INTO employee_machines (employee_id, machine_id, status, first_track_at, last_track_at)
		VALUES ($1, $2, 'active', NOW(), NOW())
		ON CONFLICT (employee_id, machine_id) WHERE deleted_at IS NULL
		DO UPDATE SET status = 'active', last_track_at = NOW(), updated_at = NOW()`,
		employeeID, regMachineID); err != nil {
		return nil, fmt.Errorf("upsert employee machine: %w", err)
	}
	if _, err := tx.Exec(ctx, `
		UPDATE employees SET tracking_status = 'tracked', is_online = TRUE, updated_at = NOW()
		WHERE employee_id = $1`, employeeID); err != nil {
		return nil, fmt.Errorf("mark employee tracked: %w", err)
	}
	if err := tx.Commit(ctx); err != nil {
		return nil, fmt.Errorf("commit tx: %w", err)
	}
	return &d, nil
}
