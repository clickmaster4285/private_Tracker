package handlers

// Server-side "PC disconnected" alerts.
//
// Heartbeat = machines.last_seen_at: POST /machines/self/heartbeat every 15 s (tracker 0.0.58+,
// sets fast_heartbeat) and POST /machines/self/sync (~every 25 s, every build).
//
//   • 60 s of silence (3 min for a PC that never sent the fast heartbeat) → one alert.
//   • The alert says WHY: the PC's last message before a clean stop (POST /machines/self/goodbye:
//     Windows shut down / the Alpha service was stopped / tracker update / tracker removal), else whether the PC still answers on
//     the network (ping: it does → the agent was killed; it does not → power or cable).
//   • Many PCs of one area (room + floor, else the same network) dropping together = ONE alert
//     for the area ("12 of 14 PCs in Room 702 lost"), not one per PC.
//   • PCs are named by seat / room / floor / officer, not by a bare computer name.
//   • Times in the text are the server's local time.
//
// machines.disconnect_alert_id points at the open alert covering a PC; the alert is resolved
// when every PC it covers answers again.

import (
	"context"
	"fmt"
	"log"
	"net/http"
	"os/exec"
	"runtime"
	"sort"
	"strings"
	"sync"
	"time"

	"github.com/labstack/echo/v4"
)

const (
	// Silence before an alert: a PC with the 15 s heartbeat / an older build (sync only).
	machineDisconnectAfterFast = 60 * time.Second
	machineDisconnectAfterSlow = 3 * time.Minute
	// A PC this quiet is "probably gone too" when deciding whether a whole area dropped.
	machineSuspectAfter = 40 * time.Second
	// Ignore PCs that have not answered in this long (retired / forgotten rows).
	machineDisconnectLookback = 7 * 24 * time.Hour
	// An area: PCs that answered within this window count as "were running".
	machineAreaWindow = 10 * time.Minute
	// One alert for an area when at least this many PCs, and at least half of it, dropped.
	machineAreaMinDown = 3
	// The goodbye must be this close to the last heartbeat to explain the silence.
	machineGoodbyeSlack = 45 * time.Second
	// A PC that stopped for a tracker update gets this long before it counts as lost.
	machineUpdateGrace = 15 * time.Minute
	// After an API start the PCs need a moment to answer again — no alerts before this.
	machineSweepBootGrace = 75 * time.Second
)

// presencePC is one PC as the sweep sees it.
type presencePC struct {
	UUID, MachineID, Hostname, Seat, Room, Floor, IPs string
	EmployeeID, Officer                               string
	LastSeen                                          time.Time
	Fast                                              bool
	GoodbyeAt                                         *time.Time
	GoodbyeReason                                     string
	Covered                                           bool // an open alert already covers it
}

func (p presencePC) quiet(now time.Time) time.Duration { return now.Sub(p.LastSeen) }

func (p presencePC) threshold() time.Duration {
	if p.Fast {
		return machineDisconnectAfterFast
	}
	return machineDisconnectAfterSlow
}

// cleanStop: the PC said goodbye right before it went quiet → reason, else "".
func (p presencePC) cleanStop() string {
	if p.GoodbyeAt == nil || p.GoodbyeReason == "" {
		return ""
	}
	d := p.LastSeen.Sub(*p.GoodbyeAt)
	if d < 0 {
		d = -d
	}
	if d > machineGoodbyeSlack {
		return ""
	}
	return p.GoodbyeReason
}

// PlaceLabel names a PC for a guard: "Seat 12, Room 702, Floor 7 — Ali Khan (CAU-92E617)".
// Parts that are not filled in are left out; with nothing filled in it is the computer name.
func PlaceLabel(seat, room, floor, officer, hostname string) string {
	parts := []string{}
	if s := strings.TrimSpace(seat); s != "" {
		parts = append(parts, "Seat "+s)
	}
	if s := strings.TrimSpace(room); s != "" {
		parts = append(parts, "Room "+s)
	}
	if s := strings.TrimSpace(floor); s != "" {
		parts = append(parts, "Floor "+s)
	}
	host := strings.TrimSpace(hostname)
	if host == "" {
		host = "unknown PC"
	}
	out := strings.Join(parts, ", ")
	officer = strings.TrimSpace(officer)
	switch {
	case out == "" && officer == "":
		return "PC " + host
	case out == "":
		return fmt.Sprintf("%s's PC (%s)", officer, host)
	case officer == "":
		return fmt.Sprintf("%s (%s)", out, host)
	default:
		return fmt.Sprintf("%s — %s (%s)", out, officer, host)
	}
}

// areaOf: the area a PC belongs to — (key, text). Room + floor when typed in, else its network.
func areaOf(p presencePC) (string, string) {
	room, floor := strings.TrimSpace(p.Room), strings.TrimSpace(p.Floor)
	if room != "" || floor != "" {
		parts := []string{}
		if room != "" {
			parts = append(parts, "Room "+room)
		}
		if floor != "" {
			parts = append(parts, "Floor "+floor)
		}
		return "place|" + strings.ToLower(room) + "|" + strings.ToLower(floor), strings.Join(parts, ", ")
	}
	if ip := firstLANIP(p.IPs); ip != "" {
		if i := strings.LastIndex(ip, "."); i > 0 {
			return "net|" + ip[:i], "network " + ip[:i] + ".x"
		}
	}
	return "", ""
}

// firstLANIP: the first IPv4 address of the PC's comma / space separated list.
func firstLANIP(ips string) string {
	for _, f := range strings.FieldsFunc(ips, func(r rune) bool { return r == ',' || r == ' ' || r == ';' }) {
		if strings.Count(f, ".") == 3 && !strings.HasPrefix(f, "127.") && !strings.HasPrefix(f, "169.254.") {
			return f
		}
	}
	return ""
}

// presenceAlert is one alert the sweep decided to raise.
type presenceAlert struct {
	Type, Severity, Reason, Notes string
	EmployeeID, MachineID         string
	PCs                           []presencePC // the PCs it covers
}

// PlanDisconnectAlerts is the pure decision: which alerts to raise now.
// answers(pc) tells whether a silent PC still answers on the network (nil = not checked).
func PlanDisconnectAlerts(pcs []presencePC, now time.Time, answers func(presencePC) *bool) []presenceAlert {
	type area struct {
		text    string
		running int
		down    []presencePC // quiet, not covered, no clean stop
		due     bool
	}
	areas := map[string]*area{}
	var out []presenceAlert
	var singles []presencePC
	for _, p := range pcs {
		q := p.quiet(now)
		key, text := areaOf(p)
		if key != "" && q < machineAreaWindow {
			a := areas[key]
			if a == nil {
				a = &area{text: text}
				areas[key] = a
			}
			a.running++
			if q >= machineSuspectAfter && !p.Covered && p.cleanStop() == "" {
				a.down = append(a.down, p)
				if q >= p.threshold() {
					a.due = true
				}
			}
		}
	}
	grouped := map[string]bool{}
	keys := make([]string, 0, len(areas))
	for k := range areas {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	for _, k := range keys {
		a := areas[k]
		if !a.due || len(a.down) < machineAreaMinDown || len(a.down)*2 < a.running {
			continue
		}
		sort.Slice(a.down, func(i, j int) bool { return a.down[i].LastSeen.Before(a.down[j].LastSeen) })
		names := make([]string, 0, len(a.down))
		for _, p := range a.down {
			grouped[p.UUID] = true
			names = append(names, PlaceLabel(p.Seat, "", "", p.Officer, p.Hostname))
		}
		list := strings.Join(names, "; ")
		out = append(out, presenceAlert{
			Type: "machines_disconnected_group", Severity: "high", Reason: "area_lost", PCs: a.down,
			Notes: clipText(fmt.Sprintf(
				"%d of %d PCs in %s stopped answering together at %s. PCs dropping at the same moment usually means a network switch or the power of that area, not %d separate events. Lost: %s.",
				len(a.down), a.running, a.text, localClock(a.down[0].LastSeen, now), len(a.down), list), 1000),
		})
	}
	for _, p := range pcs {
		if p.Covered || grouped[p.UUID] || p.quiet(now) < p.threshold() {
			continue
		}
		switch p.cleanStop() {
		case "uninstall":
			continue // "Remove tracker" already raised its own alert
		case "update":
			if p.quiet(now) < machineUpdateGrace {
				continue // installing a new version: it answers again in a few minutes
			}
		}
		singles = append(singles, p)
	}
	for _, p := range singles {
		who := PlaceLabel(p.Seat, p.Room, p.Floor, p.Officer, p.Hostname)
		last := localClock(p.LastSeen, now)
		al := presenceAlert{Type: "machine_disconnected", EmployeeID: p.EmployeeID, MachineID: p.MachineID, PCs: []presencePC{p}}
		switch p.cleanStop() {
		case "shutdown":
			al.Severity, al.Reason = "low", "shutdown"
			al.Notes = fmt.Sprintf("%s was switched off or restarted normally (Windows shut down at %s). Not a security event.", who, last)
		case "update":
			al.Severity, al.Reason = "high", "update_failed"
			al.Notes = fmt.Sprintf("%s stopped at %s to install a tracker update and has not answered since — the update did not finish. The PC is not being monitored.", who, last)
		case "service_stop":
			al.Severity, al.Reason = "critical", "agent_stopped"
			al.Notes = fmt.Sprintf("%s: the Alpha monitoring service was STOPPED at %s while Windows kept running. Only someone with administrator rights can do that — the PC is not being monitored.", who, last)
		default:
			var up *bool
			if answers != nil {
				up = answers(p)
			}
			if up != nil && *up {
				al.Severity, al.Reason = "critical", "agent_silent"
				al.Notes = fmt.Sprintf("%s is switched ON and answers on the network, but its Alpha agent has been silent since %s and sent no last message — the agent was killed or blocked. The PC is not being monitored.", who, last)
			} else {
				al.Severity, al.Reason = "high", "no_last_message"
				al.Notes = fmt.Sprintf("%s stopped answering at %s without a last message and does not answer on the network: power cut, network cable pulled, or switched off by force.", who, last)
			}
		}
		al.Notes = clipText(al.Notes, 1000)
		out = append(out, al)
	}
	return out
}

func clipText(s string, n int) string {
	if len(s) <= n {
		return s
	}
	return s[:n-1] + "…"
}

// localClock: server-local time for alert text — the time alone today, with the date otherwise.
func localClock(t, now time.Time) string {
	t, now = t.Local(), now.Local()
	if t.Year() == now.Year() && t.YearDay() == now.YearDay() {
		return t.Format("15:04:05")
	}
	return t.Format("2 Jan 15:04")
}

// pingAnswers: one ICMP echo with the system ping (no raw socket rights needed).
// nil = could not check. Most Windows PCs do not answer ping unless allowed, so only a
// positive answer is proof (the PC is on).
func pingAnswers(ctx context.Context, ip string) *bool {
	if ip == "" {
		return nil
	}
	cctx, cancel := context.WithTimeout(ctx, 3*time.Second)
	defer cancel()
	var cmd *exec.Cmd
	if runtime.GOOS == "windows" {
		cmd = exec.CommandContext(cctx, "ping", "-n", "1", "-w", "900", ip)
	} else {
		cmd = exec.CommandContext(cctx, "ping", "-c", "1", "-W", "1", ip)
	}
	out, err := cmd.Output()
	ok := err == nil && strings.Contains(strings.ToUpper(string(out)), "TTL=")
	if runtime.GOOS != "windows" {
		ok = err == nil
	}
	return &ok
}

// StartDisconnectAlertSweep watches the PC heartbeats. Runs every `every` (default 10 s).
func (h *MachineHandler) StartDisconnectAlertSweep(ctx context.Context, every time.Duration) {
	if every <= 0 || every > 15*time.Second {
		every = 10 * time.Second
	}
	go func() {
		t := time.NewTimer(machineSweepBootGrace)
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
				log.Printf("[machines] raised %d disconnect alert(s)", n)
			}
			t.Reset(every)
		}
	}()
}

func (h *MachineHandler) loadPresence(ctx context.Context) ([]presencePC, error) {
	rows, err := h.pool.Query(ctx, `
		SELECT m.id::text, m.machine_id, m.hostname, m.seat, m.room, m.floor, COALESCE(m.ip_addresses, ''),
		       m.last_seen_at, m.fast_heartbeat, m.goodbye_at, m.goodbye_reason,
		       (m.disconnect_alert_id IS NOT NULL),
		       COALESCE(o.employee_id, ''), COALESCE(e.name, '')
		FROM machines m
		LEFT JOIN LATERAL (
			SELECT a.employee_id FROM machine_assignments a
			WHERE a.machine_uuid = m.id AND a.status IN ('created', 'pending')
			ORDER BY (lower(a.windows_user) = lower(COALESCE(m.pc_status->>'userAtScreen', ''))) DESC,
			         a.updated_at DESC NULLS LAST
			LIMIT 1
		) o ON TRUE
		LEFT JOIN employees e ON e.employee_id = o.employee_id AND e.deleted_at IS NULL
		WHERE m.last_seen_at IS NOT NULL
		  AND m.last_seen_at > NOW() - make_interval(secs => $1)
		  AND COALESCE(m.machine_id, '') <> ''`, int64(machineDisconnectLookback.Seconds()))
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var out []presencePC
	for rows.Next() {
		var p presencePC
		if err := rows.Scan(&p.UUID, &p.MachineID, &p.Hostname, &p.Seat, &p.Room, &p.Floor, &p.IPs,
			&p.LastSeen, &p.Fast, &p.GoodbyeAt, &p.GoodbyeReason, &p.Covered, &p.EmployeeID, &p.Officer); err != nil {
			return nil, err
		}
		out = append(out, p)
	}
	return out, rows.Err()
}

// sweepDisconnectedMachines raises the alerts PlanDisconnectAlerts decides on.
func (h *MachineHandler) sweepDisconnectedMachines(ctx context.Context) (int, error) {
	qctx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	pcs, err := h.loadPresence(qctx)
	if err != nil {
		return 0, err
	}
	now := time.Now()
	// Ping the silent PCs at the same time (each at most ~1 s).
	var mu sync.Mutex
	pinged := map[string]*bool{}
	var wg sync.WaitGroup
	sem := make(chan struct{}, 16)
	for _, p := range pcs {
		if p.Covered || p.quiet(now) < p.threshold() || p.cleanStop() != "" {
			continue
		}
		wg.Add(1)
		go func(p presencePC) {
			defer wg.Done()
			sem <- struct{}{}
			defer func() { <-sem }()
			r := pingAnswers(qctx, firstLANIP(p.IPs))
			mu.Lock()
			pinged[p.UUID] = r
			mu.Unlock()
		}(p)
	}
	wg.Wait()
	alerts := PlanDisconnectAlerts(pcs, now, func(p presencePC) *bool { return pinged[p.UUID] })
	n := 0
	for _, a := range alerts {
		if err := h.insertPresenceAlert(qctx, a); err != nil {
			return n, err
		}
		n++
	}
	return n, nil
}

func (h *MachineHandler) insertPresenceAlert(ctx context.Context, a presenceAlert) error {
	tx, err := h.pool.Begin(ctx)
	if err != nil {
		return err
	}
	defer tx.Rollback(ctx)
	ids := make([]string, 0, len(a.PCs))
	for _, p := range a.PCs {
		ids = append(ids, p.UUID)
	}
	// Claim the PCs first: a PC that answered again, or was claimed by another alert, drops out.
	rows, err := tx.Query(ctx, `
		SELECT id::text FROM machines
		WHERE id = ANY($1::uuid[]) AND disconnect_alert_id IS NULL
		  AND last_seen_at < NOW() - make_interval(secs => $2)
		FOR UPDATE`, ids, int64(machineSuspectAfter.Seconds())-5)
	if err != nil {
		return err
	}
	var claim []string
	for rows.Next() {
		var id string
		if rows.Scan(&id) == nil {
			claim = append(claim, id)
		}
	}
	rows.Close()
	if len(claim) == 0 || (a.Type == "machines_disconnected_group" && len(claim) < machineAreaMinDown) {
		return nil // the PCs came back in the meantime; a later pass decides again
	}
	var alertID string
	if err := tx.QueryRow(ctx, `
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		VALUES (gen_random_uuid(), left($1, 50), $2, $3, $4, 'alerted', NOW(), 'open', $5)
		RETURNING id::text`, a.EmployeeID, a.MachineID, a.Type, a.Severity, a.Notes).Scan(&alertID); err != nil {
		return err
	}
	if _, err := tx.Exec(ctx, `INSERT INTO dlp_alert_evidence (alert_id, key, value) VALUES ($1, 'reason', $2), ($1, 'pcs', $3)
		ON CONFLICT DO NOTHING`, alertID, a.Reason, fmt.Sprint(len(claim))); err != nil {
		return err
	}
	if _, err := tx.Exec(ctx, `UPDATE machines SET disconnect_alert_id = $2 WHERE id = ANY($1::uuid[])`, claim, alertID); err != nil {
		return err
	}
	return tx.Commit(ctx)
}

// resolveDisconnectAlerts: this PC answers again. Its alert is resolved once every PC the
// alert covers is back.
func (h *MachineHandler) resolveDisconnectAlerts(ctx context.Context, machineUUID string) {
	stamp := localClock(time.Now(), time.Now())
	_, err := h.pool.Exec(ctx, `
		WITH back AS (
			UPDATE machines m SET disconnect_alert_id = NULL
			FROM (SELECT id, disconnect_alert_id AS alert FROM machines WHERE id = $1 FOR UPDATE) old
			WHERE m.id = old.id AND old.alert IS NOT NULL
			RETURNING old.alert AS alert, m.hostname
		)
		UPDATE dlp_alerts d SET
			status = CASE WHEN left_over.n = 0 THEN 'resolved' ELSE d.status END,
			notes = left(d.notes || CASE
				WHEN left_over.n = 0 AND d.type = 'machines_disconnected_group' THEN ' All PCs answered again by ' || $2 || '.'
				WHEN left_over.n = 0 THEN ' Answered again at ' || $2 || '.'
				ELSE '' END, 1000)
		FROM back, LATERAL (
			SELECT count(*) AS n FROM machines o WHERE o.disconnect_alert_id = back.alert AND o.id <> $1
		) left_over
		WHERE d.id = back.alert AND d.status IN ('open', 'investigating')`, machineUUID, stamp)
	if err != nil {
		log.Printf("[machines] resolve disconnect alert: %v", err)
	}
}

// Heartbeat handles POST /api/v1/machines/self/heartbeat (machine token) — every 15 s.
func (h *MachineHandler) Heartbeat(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	var covered bool
	if err := h.pool.QueryRow(ctx, `
		UPDATE machines SET last_seen_at = NOW(), fast_heartbeat = TRUE
		WHERE id = $1 RETURNING (disconnect_alert_id IS NOT NULL)`, mid).Scan(&covered); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Heartbeat failed")
	}
	if covered {
		h.resolveDisconnectAlerts(ctx, mid)
	}
	return c.JSON(http.StatusOK, map[string]any{"ok": true, "everySec": 15})
}

// Goodbye handles POST /api/v1/machines/self/goodbye (machine token): the PC's last message
// before a clean stop, so the disconnect alert can say why.
func (h *MachineHandler) Goodbye(c echo.Context) error {
	var req struct {
		Reason string `json:"reason"`
	}
	_ = c.Bind(&req)
	reason := strings.ToLower(strings.TrimSpace(req.Reason))
	switch reason {
	case "shutdown", "service_stop", "update", "uninstall":
	default:
		return apiErr(c, http.StatusBadRequest, "reason must be shutdown, service_stop, update or uninstall")
	}
	if _, err := h.pool.Exec(c.Request().Context(), `
		UPDATE machines SET goodbye_at = NOW(), goodbye_reason = $2, last_seen_at = NOW() WHERE id = $1`,
		c.Get("machineUuid").(string), reason); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Goodbye failed")
	}
	return c.JSON(http.StatusOK, map[string]bool{"ok": true})
}
