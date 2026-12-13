package handlers

// Server-side "PC disconnected" alerts.
//
// The PC's fleet heartbeat is machines.last_seen_at (refreshed by POST /machines/self/sync).
// The web marks a PC online when last_seen_at is < 90s old. This sweep waits a short grace
// (3 min) so a brief API restart does not spam, then inserts one open dlp_alerts row
// (type machine_disconnected) per PC. When the PC syncs again after being gone longer than
// that grace, open disconnect alerts for that machine are resolved.

import (
	"context"
	"log"
	"time"
)

// How long without a sync before the server raises machine_disconnected.
// Longer than the 90s "online" chip so brief blips / API restarts do not alert.
const machineDisconnectAfter = 3 * time.Minute

// Ignore PCs that have not synced in this long (never flood for retired / forgotten rows).
const machineDisconnectLookback = 7 * 24 * time.Hour

// StartDisconnectAlertSweep watches machines.last_seen_at and raises All Alerts when a PC
// drops off the server. Runs every `every` (default 30 s).
func (h *MachineHandler) StartDisconnectAlertSweep(ctx context.Context, every time.Duration) {
	if every <= 0 {
		every = 30 * time.Second
	}
	go func() {
		// First pass after a short delay so boot / migration settle.
		t := time.NewTimer(20 * time.Second)
		defer t.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-t.C:
			}
			n, err := h.sweepDisconnectedMachines(ctx)
			if err != nil && ctx.Err() == nil {
				log.Printf("[machines] disconnect alert sweep: %v", err)
			} else if n > 0 {
				log.Printf("[machines] raised machine_disconnected for %d PC(s)", n)
			}
			t.Reset(every)
		}
	}()
}

// sweepDisconnectedMachines inserts one open machine_disconnected alert per PC that has
// gone quiet past the grace window and does not already have an open alert of that type.
func (h *MachineHandler) sweepDisconnectedMachines(ctx context.Context) (int, error) {
	qctx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	afterSec := int64(machineDisconnectAfter.Seconds())
	lookbackSec := int64(machineDisconnectLookback.Seconds())
	rows, err := h.pool.Query(qctx, `
		WITH candidates AS (
			SELECT m.id, m.machine_id, m.hostname, m.last_seen_at,
			       COALESCE((
			           SELECT a.employee_id FROM machine_assignments a
			           WHERE a.machine_uuid = m.id AND a.status IN ('created', 'pending')
			             AND lower(a.windows_user) = lower(COALESCE(m.pc_status->>'userAtScreen', ''))
			           LIMIT 1
			       ), (
			           SELECT a.employee_id FROM machine_assignments a
			           WHERE a.machine_uuid = m.id AND a.status IN ('created', 'pending')
			           ORDER BY a.updated_at DESC NULLS LAST
			           LIMIT 1
			       ), '') AS employee_id
			FROM machines m
			WHERE m.last_seen_at IS NOT NULL
			  AND m.last_seen_at < NOW() - make_interval(secs => $1)
			  AND m.last_seen_at > NOW() - make_interval(secs => $2)
			  AND COALESCE(NULLIF(m.machine_id, ''), '') <> ''
			  AND NOT EXISTS (
			      SELECT 1 FROM dlp_alerts d
			      WHERE d.machine_id = m.machine_id
			        AND d.type = 'machine_disconnected'
			        AND d.status = 'open'
			  )
		)
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		SELECT gen_random_uuid(),
		       left(c.employee_id, 50),
		       c.machine_id,
		       'machine_disconnected',
		       'high',
		       'alerted',
		       NOW(),
		       'open',
		       left(format(
		           'PC "%s" disconnected from the server (no heartbeat for more than %s; last seen %s UTC).',
		           COALESCE(NULLIF(c.hostname, ''), 'unknown'),
		           $3::text,
		           to_char(c.last_seen_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS')
		       ), 1000)
		FROM candidates c
		RETURNING id`,
		afterSec, lookbackSec, machineDisconnectAfter.String())
	if err != nil {
		return 0, err
	}
	defer rows.Close()
	n := 0
	for rows.Next() {
		n++
	}
	return n, rows.Err()
}

// resolveDisconnectAlerts marks open machine_disconnected rows resolved when this PC syncs
// again after being offline past the grace window.
func (h *MachineHandler) resolveDisconnectAlerts(ctx context.Context, machineUUID string) {
	_, err := h.pool.Exec(ctx, `
		UPDATE dlp_alerts d SET
			status = 'resolved',
			notes = left(
				CASE
					WHEN d.notes ILIKE '% Reconnected %' THEN d.notes
					ELSE d.notes || ' Reconnected at ' ||
					     to_char(NOW() AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI') || ' UTC.'
				END, 1000)
		FROM machines m
		WHERE m.id = $1
		  AND d.machine_id = m.machine_id
		  AND d.type = 'machine_disconnected'
		  AND d.status = 'open'`, machineUUID)
	if err != nil {
		log.Printf("[machines] resolve machine_disconnected: %v", err)
	}
}
