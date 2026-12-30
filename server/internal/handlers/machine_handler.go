package handlers

// PC-first registration + Windows account provisioning (migration 090).
//
// Flow:
//  1. DlpService on a freshly installed PC  → POST /api/v1/machines/register   (X-Install-Key)
//     gets its own machine token (the PC is known before any employee logs in).
//  2. Admin on the web                      → POST /api/v1/machines/:id/assignments {employeeId}
//     the server picks a Windows user name from the employee's name.
//  3. DlpService every minute               → POST /api/v1/machines/self/sync  (Authorization: Machine <tok>)
//     reports PC info (hostname, IPs, MAC, OS) + what it created; gets the account list back,
//     then creates / disables local Windows accounts to match.
//  4. Tracker starts inside such an account → asks DlpService over its pipe; the service
//     (which knows the caller's real SID) calls POST /api/v1/machines/self/login-code and
//     gets a one-time secret for the normal /auth/employee-login — no password typed.
//  5. Admin on the web                      → PUT /api/v1/machines/:id/assignments/:employeeId/tracking
//     "Remove restrictions" for one employee on one PC (optionally for N minutes) or re-add them
//     (machine_tracking.go, migration 103); the PC gets it in accounts[] of its next sync.

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"strings"
	"sync"
	"time"
	"unicode"

	"github.com/alpha-ai-tracker/server/internal/dto"
	goredis "github.com/alpha-ai-tracker/server/internal/redis"
	"github.com/alpha-ai-tracker/server/internal/repository"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

// MachineHandler serves the /api/v1/machines endpoints.
type MachineHandler struct {
	pool       *pgxpool.Pool
	// Per-PC certificate check (device_cert_verify.go); nil = not wired.
	certGate *DeviceCertHandler
	redis      *goredis.Client
	installKey string

	// Long-poll wake-ups: machine UUID -> waiting PCs. A change for a PC (assignment,
	// password, admin setting) wakes its open /self/wait at once instead of the next poll.
	mu      sync.Mutex
	waiters map[string][]chan struct{}
	// dirty: a change happened while the PC was busy (not waiting). Its next /self/wait
	// returns at once instead of the change being lost until the next heartbeat.
	dirty map[string]bool

	// Real-time push to open web PCs pages (machine_events.go).
	events *machineEvents

	// Server-side RBAC for destructive actions ("Remove tracker" = company admin only).
	access *services.AccessChecker

	// Face Gate templates (machine_face_gate.go).
	faces *services.FaceService

	// DLP policy pull / ack with the PC's own token (machine_dlp.go).
	dlp *services.DlpService

	// Org desktop wallpaper: "wallpaper" object in the sync answer (wallpaper_handler.go).
	wallpaper *services.WallpaperService

	// Shifts of every employee assigned to the PC, same code as /schedules/me (machine_shifts.go).
	shifts *services.TimeAttendanceService
}

// NewMachineHandler creates the handler. installKey empty = PC registration is turned off.
func NewMachineHandler(pool *pgxpool.Pool, redis *goredis.Client, installKey string) *MachineHandler {
	return &MachineHandler{pool: pool, redis: redis, installKey: strings.TrimSpace(installKey),
		waiters: map[string][]chan struct{}{}, dirty: map[string]bool{}, events: newMachineEvents()}
}

// ─── DTOs ───────────────────────────────────────────────────────────────────

type machineInfoRequest struct {
	MachineID     string   `json:"machineId"`
	Hostname      string   `json:"hostname"`
	IPAddresses   []string `json:"ipAddresses"`
	MacAddress    string   `json:"macAddress"`
	OsName        string   `json:"osName"`
	OsVersion     string   `json:"osVersion"`
	ClientVersion string   `json:"clientVersion"`
}

type machineAccountReport struct {
	EmployeeID  string `json:"employeeId"`
	WindowsUser string `json:"windowsUser"`
	WindowsSid  string `json:"windowsSid"`
	Status      string `json:"status"` // created | failed | removed
	Error       string `json:"error"`
}

type machineCommandResult struct {
	ID     string `json:"id"`
	Status string `json:"status"` // applied | failed
	Error  string `json:"error"`
}

type machineSyncRequest struct {
	machineInfoRequest
	Reports        []machineAccountReport `json:"reports"`
	Hardware       json.RawMessage        `json:"hardware"`
	LocalAccounts  json.RawMessage        `json:"localAccounts"`
	PcStatus       json.RawMessage        `json:"pcStatus"`
	CommandResults []machineCommandResult `json:"commandResults"`
	AdminStatus    *string                `json:"adminStatus"`
}

type machineCommand struct {
	ID       string `json:"id"`
	Kind     string `json:"kind"`
	User     string `json:"user"`
	Password string `json:"password,omitempty"`
}

type machineAccount struct {
	EmployeeID  string `json:"employeeId"`
	Name        string `json:"name"`
	WindowsUser string `json:"windowsUser"`
	WindowsSid  string `json:"windowsSid"` // SID the PC reported ('' while pending)
	Present     bool   `json:"present"`    // true = account must exist + be enabled; false = disable it
	// "Remove restrictions" for this employee on this PC (migration 103, machine_tracking.go).
	// Only true while present and in effect; PCs before 0.0.20 ignore these fields.
	TrackingStopped      bool       `json:"trackingStopped"`
	TrackingStoppedAt    *time.Time `json:"trackingStoppedAt"`
	TrackingStoppedBy    string     `json:"trackingStoppedBy"`    // admin display name
	TrackingStoppedUntil *time.Time `json:"trackingStoppedUntil"` // null = until an admin re-adds them
}

type machineAssignmentView struct {
	EmployeeID   string    `json:"employeeId"`
	EmployeeName string    `json:"employeeName"`
	WindowsUser  string    `json:"windowsUser"`
	WindowsSid   string    `json:"windowsSid"`
	Status       string    `json:"status"`
	LastError    string    `json:"lastError"`
	UpdatedAt    time.Time `json:"updatedAt"`
	// Restrictions removed for this employee on this PC right now (switch on, end time not reached).
	TrackingStopped      bool       `json:"trackingStopped"`
	TrackingStoppedAt    *time.Time `json:"trackingStoppedAt"`
	TrackingStoppedBy    string     `json:"trackingStoppedBy"`    // admin display name
	TrackingStoppedUntil *time.Time `json:"trackingStoppedUntil"` // null = until an admin re-adds them
	// The PC reports it has applied the removal (pcStatus.trackingStopped lists this employee).
	PcTrackingStopped bool `json:"pcTrackingStopped"`
}

type machineView struct {
	ID            string                  `json:"id"`
	MachineID     string                  `json:"machineId"`
	Hostname      string                  `json:"hostname"`
	IPAddresses   []string                `json:"ipAddresses"`
	MacAddress    string                  `json:"macAddress"`
	OsName        string                  `json:"osName"`
	OsVersion     string                  `json:"osVersion"`
	ClientVersion string                  `json:"clientVersion"`
	Status        string                  `json:"status"`
	Online        bool                    `json:"online"`
	// Updating: the PC is briefly offline because it is applying a tracker update (it said
	// goodbye with reason "update"). The web shows "Updating…" instead of "Offline".
	Updating      bool                    `json:"updating"`
	GoodbyeAt     *time.Time              `json:"-"`
	GoodbyeReason string                  `json:"-"`
	RegisteredAt  time.Time               `json:"registeredAt"`
	LastSeenAt    time.Time               `json:"lastSeenAt"`
	Assignments   []machineAssignmentView `json:"assignments"`
	Hardware      json.RawMessage         `json:"hardware"`
	LocalAccounts json.RawMessage         `json:"localAccounts"`
	PcStatus      json.RawMessage         `json:"pcStatus"`
	FaceGate      bool                    `json:"faceGate"`
	AwayLockSec   int                     `json:"awayLockSec"`
	WebcamAlways  bool                    `json:"webcamAlwaysOn"`
	// Where the PC stands (typed on the web): shown in alerts instead of the computer name.
	Seat         string                 `json:"seat"`
	Room         string                 `json:"room"`
	Floor        string                 `json:"floor"`
	AdminAccount string                 `json:"adminAccount"`
	AdminProtect bool                   `json:"adminProtect"`
	AdminStatus  string                 `json:"adminStatus"`
	LastPassword *machinePasswordStatus `json:"lastPassword"`
	// Latest "Remove tracker" request: pending → sent → applied (uninstalling) / failed.
	LastUninstall *machinePasswordStatus `json:"lastUninstall"`
	// The PC's tracker honours "Remove restrictions" per employee (client_version >= 0.0.20).
	SupportsTrackingStop bool `json:"supportsTrackingStop"`
}

type machinePasswordStatus struct {
	User      string    `json:"user"`
	Status    string    `json:"status"`
	Error     string    `json:"error"`
	UpdatedAt time.Time `json:"updatedAt"`
}

func apiErr(c echo.Context, code int, msg string) error {
	return c.JSON(code, dto.APIError{Code: code, Message: msg})
}

func hashToken(raw string) string {
	h := sha256.Sum256([]byte(raw))
	return hex.EncodeToString(h[:])
}

func clip(s string, n int) string {
	s = strings.TrimSpace(s)
	if len(s) > n {
		return s[:n]
	}
	return s
}

func joinIPs(ips []string) string {
	out := make([]string, 0, len(ips))
	for _, ip := range ips {
		if ip = strings.TrimSpace(ip); ip != "" && len(out) < 16 {
			out = append(out, clip(ip, 64))
		}
	}
	return strings.Join(out, ",")
}

func splitIPs(s string) []string {
	if s == "" {
		return []string{}
	}
	return strings.Split(s, ",")
}

// ─── 1. PC registration (install key) ───────────────────────────────────────

// Register handles POST /api/v1/machines/register. Re-registering the same machineId
// (reinstall) rotates its token; assignments are kept.
func (h *MachineHandler) Register(c echo.Context) error {
	if h.installKey == "" {
		return apiErr(c, http.StatusServiceUnavailable, "PC registration is off (MACHINE_INSTALL_KEY not set on the server)")
	}
	got := strings.TrimSpace(c.Request().Header.Get("X-Install-Key"))
	if subtle.ConstantTimeCompare([]byte(got), []byte(h.installKey)) != 1 {
		return apiErr(c, http.StatusUnauthorized, "Invalid install key")
	}
	var req machineInfoRequest
	if err := c.Bind(&req); err != nil || strings.TrimSpace(req.MachineID) == "" {
		return apiErr(c, http.StatusBadRequest, "machineId is required")
	}
	if h.certGate != nil {
		if ok, gerr := h.certGate.RegisterGate(c, clip(req.MachineID, 255)); !ok {
			return gerr
		}
	}

	buf := make([]byte, 32)
	if _, err := rand.Read(buf); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to generate token")
	}
	raw := "mach_tok_" + hex.EncodeToString(buf)

	var id string
	ips := joinIPs(req.IPAddresses)
	mac := clip(req.MacAddress, 64)
	err := h.pool.QueryRow(c.Request().Context(), `
		INSERT INTO machines (machine_id, hostname, ip_addresses, mac_address, os_name, os_version,
		                      client_version, token_hash, last_seen_at)
		VALUES ($1,$2,$3,$4,$5,$6,$7,$8,NOW())
		ON CONFLICT (machine_id) DO UPDATE SET
			hostname = EXCLUDED.hostname, ip_addresses = EXCLUDED.ip_addresses,
			mac_address = EXCLUDED.mac_address, os_name = EXCLUDED.os_name,
			os_version = EXCLUDED.os_version, client_version = EXCLUDED.client_version,
			token_hash = EXCLUDED.token_hash, last_seen_at = NOW()
		RETURNING id`,
		clip(req.MachineID, 255), clip(req.Hostname, 255), ips,
		mac, clip(req.OsName, 128), clip(req.OsVersion, 128),
		clip(req.ClientVersion, 50), hashToken(raw)).Scan(&id)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to register PC: "+err.Error())
	}
	// One NIC / one LAN IP → this PC only (stale DHCP / reinstall rows must not keep them).
	h.retireSameMAC(c.Request().Context(), id, mac)
	h.claimLANAddresses(c.Request().Context(), id, ips)
	h.events.broadcast(id)
	return c.JSON(http.StatusOK, map[string]string{"machineUuid": id, "machineToken": raw})
}

// SetDeviceCertGate wires the per-PC certificate check into MachineAuth and Register.
func (h *MachineHandler) SetDeviceCertGate(g *DeviceCertHandler) { h.certGate = g }

// MachineAuth authenticates "Authorization: Machine <token>" and stores the machine UUID.
func (h *MachineHandler) MachineAuth(next echo.HandlerFunc) echo.HandlerFunc {
	return func(c echo.Context) error {
		authz := c.Request().Header.Get("Authorization")
		const prefix = "Machine "
		if !strings.HasPrefix(authz, prefix) {
			return apiErr(c, http.StatusUnauthorized, "Missing machine token")
		}
		var id, status string
		err := h.pool.QueryRow(c.Request().Context(),
			`SELECT id, status FROM machines WHERE token_hash = $1 AND token_hash <> ''`,
			hashToken(strings.TrimSpace(authz[len(prefix):]))).Scan(&id, &status)
		if errors.Is(err, pgx.ErrNoRows) {
			return apiErr(c, http.StatusUnauthorized, "Unknown machine token")
		}
		if err != nil {
			return apiErr(c, http.StatusInternalServerError, "Machine auth failed")
		}
		if status != "active" {
			return apiErr(c, http.StatusForbidden, "This PC is disabled")
		}
		c.Set("machineUuid", id)
		if h.certGate != nil {
			if ok, gerr := h.certGate.MachineAuthGate(c, id); !ok {
				return gerr
			}
		}
		return next(c)
	}
}

// ─── 2. PC sync (machine token) ─────────────────────────────────────────────

// Sync handles POST /api/v1/machines/self/sync: refresh PC info, apply the PC's account
// reports, return the accounts the PC must have.
func (h *MachineHandler) Sync(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	var req machineSyncRequest
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}

	ips := joinIPs(req.IPAddresses)
	mac := clip(req.MacAddress, 64)
	var prevSeen time.Time
	if err := h.pool.QueryRow(ctx, `
		WITH prev AS (SELECT last_seen_at AS p FROM machines WHERE id = $1)
		UPDATE machines SET
			hostname       = COALESCE(NULLIF($2,''), hostname),
			ip_addresses   = COALESCE(NULLIF($3,''), ip_addresses),
			mac_address    = COALESCE(NULLIF($4,''), mac_address),
			os_name        = COALESCE(NULLIF($5,''), os_name),
			os_version     = COALESCE(NULLIF($6,''), os_version),
			client_version = COALESCE(NULLIF($7,''), client_version),
			last_seen_at   = NOW()
		WHERE id = $1
		RETURNING (SELECT p FROM prev)`,
		mid, clip(req.Hostname, 255), ips, mac,
		clip(req.OsName, 128), clip(req.OsVersion, 128), clip(req.ClientVersion, 50)).Scan(&prevSeen); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to update PC info")
	}
	// Exclusive identity: same NIC collapses to this row; LAN IPs leave every other row.
	if mac != "" {
		h.retireSameMAC(ctx, mid, mac)
	}
	if ips != "" {
		h.claimLANAddresses(ctx, mid, ips)
	}
	// The Employees page shows each login's tracker version. A login is made once, so after
	// the PC auto-updates that number went stale — keep it equal to the PC's version.
	if v := strings.TrimSuffix(strings.TrimSpace(req.ClientVersion), ".0"); strings.Count(v, ".") == 2 {
		_, _ = h.pool.Exec(ctx, `
			UPDATE employee_devices d SET client_version = $2
			FROM machines m
			WHERE m.id = $1 AND d.revoked_at IS NULL AND lower(d.device_name) = lower(m.hostname)
			  AND d.client_version <> $2`, mid, clip(v, 50))
	}

	for _, r := range req.Reports {
		switch r.Status {
		case "created":
			// Only a live assignment can become created; a removing one stays removing.
			_, _ = h.pool.Exec(ctx, `
				UPDATE machine_assignments SET status='created', windows_sid=$4, last_error='', updated_at=NOW()
				WHERE machine_uuid=$1 AND employee_id=$2 AND lower(windows_user)=lower($3)
				  AND status IN ('pending','failed','created')`,
				mid, r.EmployeeID, r.WindowsUser, clip(r.WindowsSid, 200))
		case "failed":
			_, _ = h.pool.Exec(ctx, `
				UPDATE machine_assignments SET status='failed', last_error=$4, updated_at=NOW()
				WHERE machine_uuid=$1 AND employee_id=$2 AND lower(windows_user)=lower($3)
				  AND status IN ('pending','failed','created')`,
				mid, r.EmployeeID, r.WindowsUser, clip(r.Error, 500))
		case "removed":
			_, _ = h.pool.Exec(ctx, `
				UPDATE machine_assignments SET status='removed', updated_at=NOW()
				WHERE machine_uuid=$1 AND employee_id=$2 AND lower(windows_user)=lower($3)
				  AND status <> 'removed'`,
				mid, r.EmployeeID, r.WindowsUser)
			_ = h.endTrackingOnMachine(ctx, mid, r.EmployeeID)
		}
	}

	if raw := req.Hardware; len(raw) > 2 && string(raw) != "null" {
		_, _ = h.pool.Exec(ctx, `UPDATE machines SET hardware = $2 WHERE id = $1`, mid, []byte(raw))
	}
	if raw := req.LocalAccounts; len(raw) > 1 && string(raw) != "null" {
		_, _ = h.pool.Exec(ctx, `UPDATE machines SET local_accounts = $2 WHERE id = $1`, mid, []byte(raw))
	}
	if req.AdminStatus != nil {
		_, _ = h.pool.Exec(ctx, `UPDATE machines SET admin_status = $2 WHERE id = $1`, mid, clip(*req.AdminStatus, 300))
	}
	if raw := req.PcStatus; len(raw) > 2 && string(raw) != "null" {
		_, _ = h.pool.Exec(ctx, `UPDATE machines SET pc_status = $2 WHERE id = $1`, mid, []byte(raw))
	}
	for _, r := range req.CommandResults {
		if r.Status == "applied" || r.Status == "failed" {
			_, _ = h.pool.Exec(ctx, `
				UPDATE machine_commands SET status=$3, error=$4, secret='', updated_at=NOW()
				WHERE id::text=$2 AND machine_uuid=$1`, mid, r.ID, r.Status, clip(r.Error, 500))
		}
	}

	// Push to open web pages when this sync changed something or the PC came back online.
	cameBack := !prevSeen.IsZero() && time.Since(prevSeen) > machineSuspectAfter
	if cameBack {
		h.resolveDisconnectAlerts(ctx, mid)
	}
	if len(req.Reports) > 0 || len(req.CommandResults) > 0 || req.AdminStatus != nil ||
		(len(req.Hardware) > 2 && string(req.Hardware) != "null") ||
		(len(req.LocalAccounts) > 1 && string(req.LocalAccounts) != "null") ||
		(len(req.PcStatus) > 2 && string(req.PcStatus) != "null") ||
		time.Since(prevSeen) > 90*time.Second {
		h.events.broadcast(mid)
	}

	rows, err := h.pool.Query(ctx, `
		SELECT a.employee_id, e.name, a.windows_user, a.windows_sid,
		       (a.status IN ('pending','created','failed') AND e.deleted_at IS NULL) AS present,
		       `+trackingColsSQL+`
		FROM machine_assignments a
		JOIN employees e ON e.employee_id = a.employee_id
		`+trackingUserJoinSQL+`
		WHERE a.machine_uuid = $1 AND a.status <> 'removed'
		ORDER BY a.created_at`, mid)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load accounts")
	}
	defer rows.Close()
	accounts := []machineAccount{}
	for rows.Next() {
		var a machineAccount
		if err := rows.Scan(&a.EmployeeID, &a.Name, &a.WindowsUser, &a.WindowsSid, &a.Present,
			&a.TrackingStopped, &a.TrackingStoppedAt, &a.TrackingStoppedBy, &a.TrackingStoppedUntil); err == nil {
			if !a.Present { // an account being removed is never unrestricted
				a.TrackingStopped, a.TrackingStoppedAt, a.TrackingStoppedBy, a.TrackingStoppedUntil = false, nil, "", nil
			}
			accounts = append(accounts, a)
		}
	}
	rows.Close()

	// Hand out pending commands once; the password is wiped from the row in the same step.
	commands := []machineCommand{}
	crow, err := h.pool.Query(ctx, `
		WITH c AS (
			SELECT id, kind, target_user, secret FROM machine_commands
			WHERE machine_uuid = $1 AND status = 'pending' ORDER BY created_at FOR UPDATE)
		UPDATE machine_commands m SET status = 'sent', secret = '', updated_at = NOW()
		FROM c WHERE m.id = c.id
		RETURNING c.id::text, c.kind, c.target_user, c.secret`, mid)
	if err == nil {
		for crow.Next() {
			var cmd machineCommand
			if crow.Scan(&cmd.ID, &cmd.Kind, &cmd.User, &cmd.Password) == nil {
				commands = append(commands, cmd)
			}
		}
		crow.Close()
	}

	var adminAccount, seat, room, floor string
	var adminProtect, faceGate, webcamAlways bool
	var awayLockSec int
	_ = h.pool.QueryRow(ctx, `SELECT admin_account, admin_protect, face_gate, away_lock_sec, webcam_always_on,
		seat, room, floor
		FROM machines WHERE id = $1`, mid).
		Scan(&adminAccount, &adminProtect, &faceGate, &awayLockSec, &webcamAlways, &seat, &room, &floor)
	// Latest published DLP policy version: the PC pulls the policy as soon as this changes
	// (NotifyAll wakes its long-poll on publish), even when no tracker socket is connected.
	var policyVersion int64
	_ = h.pool.QueryRow(ctx, `SELECT COALESCE(MAX(version), 0) FROM dlp_policy_versions`).Scan(&policyVersion)
	resp := map[string]any{
		"accounts": accounts,
		"commands": commands,
		"admin":    map[string]any{"account": adminAccount, "protect": adminProtect},
		"faceGate": faceGate,
		"pcSettings": map[string]any{
			"awayLockSec":    awayLockSec,
			"webcamAlwaysOn": webcamAlways,
			"seat":           seat,
			"room":           room,
			"floor":          floor,
		},
		"policyVersion": policyVersion,
	}
	// Org desktop wallpaper: {active:true, sha256, bytes, contentType, style, version} or
	// {active:false, version}. Left out when it cannot be read — the PC keeps what it has.
	if h.wallpaper != nil {
		if wp, err := h.wallpaper.ForMachine(ctx); err == nil && wp != nil {
			resp["wallpaper"] = wp
		}
	}
	return c.JSON(http.StatusOK, resp)
}

// Wait handles POST /api/v1/machines/self/wait: held open up to 25 s and answered the
// moment something changes for this PC, so the PC acts in about a second.
func (h *MachineHandler) Wait(c echo.Context) error {
	mid := c.Get("machineUuid").(string)
	ch := make(chan struct{}, 1)
	h.mu.Lock()
	if h.dirty[mid] {
		delete(h.dirty, mid)
		h.mu.Unlock()
		return c.JSON(http.StatusOK, map[string]bool{"changed": true})
	}
	h.waiters[mid] = append(h.waiters[mid], ch)
	h.mu.Unlock()
	defer func() {
		h.mu.Lock()
		list := h.waiters[mid]
		for i, w := range list {
			if w == ch {
				h.waiters[mid] = append(list[:i], list[i+1:]...)
				break
			}
		}
		if len(h.waiters[mid]) == 0 {
			delete(h.waiters, mid)
		}
		h.mu.Unlock()
	}()
	select {
	case <-ch:
		return c.JSON(http.StatusOK, map[string]bool{"changed": true})
	case <-time.After(25 * time.Second):
		return c.JSON(http.StatusOK, map[string]bool{"changed": false})
	case <-c.Request().Context().Done():
		return nil
	}
}

// Notify wakes every open /self/wait of one PC (used by OS Deploy post-install identity push).
func (h *MachineHandler) Notify(mid string) { h.notify(mid) }

// notify wakes every open /self/wait of one PC.
func (h *MachineHandler) notify(mid string) {
	h.events.broadcast(mid)
	h.mu.Lock()
	defer h.mu.Unlock()
	if len(h.waiters[mid]) == 0 {
		h.dirty[mid] = true // PC is busy syncing — its next wait returns at once
		return
	}
	for _, ch := range h.waiters[mid] {
		select {
		case ch <- struct{}{}:
		default:
		}
	}
}

// NotifyAll wakes every PC for a fleet-wide change (a new DLP / runtime policy version).
// Waiting PCs sync at once and see the new policyVersion; a PC that is busy syncing sees it
// on its next sync (≤ ~25 s). Returns the number of PCs woken.
func (h *MachineHandler) NotifyAll() int {
	h.mu.Lock()
	defer h.mu.Unlock()
	n := 0
	for _, list := range h.waiters {
		for _, ch := range list {
			select {
			case ch <- struct{}{}:
			default:
			}
		}
		n++
	}
	return n
}

// SetAdmin handles PUT /api/v1/machines/:id/admin {account, protect}: which local account
// the web manages, and whether the PC keeps it enabled with its profile delete-protected.
func (h *MachineHandler) SetAdmin(c echo.Context) error {
	var req struct {
		Account string `json:"account"`
		Protect bool   `json:"protect"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	req.Account = strings.TrimSpace(req.Account)
	if req.Protect && req.Account == "" {
		return apiErr(c, http.StatusBadRequest, "Choose the administrator account to protect")
	}
	tag, err := h.pool.Exec(c.Request().Context(), `
		UPDATE machines SET admin_account=$2, admin_protect=$3, admin_status='' WHERE id=$1`,
		c.Param("id"), clip(req.Account, 20), req.Protect)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save: "+err.Error())
	}
	if tag.RowsAffected() == 0 {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	h.notify(c.Param("id"))
	return c.JSON(http.StatusOK, map[string]string{"status": "saved"})
}

// SetPassword handles POST /api/v1/machines/:id/admin-password {user, password}. The
// password is kept only until the PC collects it (then wiped) and is never returned.
func (h *MachineHandler) SetPassword(c echo.Context) error {
	var req struct {
		User     string `json:"user"`
		Password string `json:"password"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	req.User = strings.TrimSpace(req.User)
	if req.User == "" {
		return apiErr(c, http.StatusBadRequest, "Choose the account")
	}
	if len(req.Password) < 8 || len(req.Password) > 127 {
		return apiErr(c, http.StatusBadRequest, "Password must be 8-127 characters")
	}
	ctx := c.Request().Context()
	var exists bool
	if err := h.pool.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machines WHERE id=$1)`, c.Param("id")).Scan(&exists); err != nil || !exists {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	// A newer password replaces one the PC has not collected yet.
	_, _ = h.pool.Exec(ctx, `
		UPDATE machine_commands SET status='failed', error='replaced by a newer password', secret='', updated_at=NOW()
		WHERE machine_uuid=$1 AND kind='set_password' AND status='pending'`, c.Param("id"))
	if _, err := h.pool.Exec(ctx, `
		INSERT INTO machine_commands (machine_uuid, kind, target_user, secret)
		VALUES ($1, 'set_password', $2, $3)`, c.Param("id"), clip(req.User, 20), req.Password); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to queue password: "+err.Error())
	}
	h.notify(c.Param("id"))
	return c.JSON(http.StatusOK, map[string]string{"status": "queued"})
}

// SetAccessChecker enables the company-admin check on Uninstall.
func (h *MachineHandler) SetAccessChecker(a *services.AccessChecker) { h.access = a }

// Uninstall handles POST /api/v1/machines/:id/uninstall — "Remove tracker" on the PC page.
// Company admin only. The PC's service picks the command up on its next sync (seconds while it
// is online), clears every policy (AppLocker, lockdown, USB, …) and runs the uninstaller.
// Two-person approval: this does NOT remove the tracker. It opens a removal REQUEST that a
// SECOND administrator must approve (see ApproveRemoval). Only then is the uninstall queued.
func (h *MachineHandler) Uninstall(c echo.Context) error {
	ctx := c.Request().Context()
	userID, _ := c.Get("user_id").(string)
	if h.access == nil {
		return apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	_, isAdmin, _, err := h.access.Check(ctx, userID)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !isAdmin {
		return apiErr(c, http.StatusForbidden, "Only the company admin can remove the tracker from a PC")
	}
	id := c.Param("id")
	var exists bool
	if err := h.pool.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machines WHERE id=$1)`, id).Scan(&exists); err != nil || !exists {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	// Already being removed, or a request is already open.
	var pending bool
	_ = h.pool.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machine_commands
		WHERE machine_uuid=$1 AND kind='uninstall' AND status IN ('pending','sent'))`, id).Scan(&pending)
	if pending {
		return c.JSON(http.StatusOK, map[string]string{"status": "already_queued"})
	}
	var reqExists bool
	_ = h.pool.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machine_removal_requests
		WHERE machine_uuid=$1 AND status='pending')`, id).Scan(&reqExists)
	if reqExists {
		return c.JSON(http.StatusOK, map[string]string{"status": "already_requested"})
	}
	var reason string
	var body struct {
		Reason string `json:"reason"`
	}
	if c.Bind(&body) == nil {
		reason = strings.TrimSpace(body.Reason)
	}
	if _, err := h.pool.Exec(ctx, `INSERT INTO machine_removal_requests
		(machine_uuid, requested_by, requested_by_name, reason) VALUES ($1, $2, $3, $4)`,
		id, userID, h.userName(ctx, userID), reason); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to open the removal request: "+err.Error())
	}
	return c.JSON(http.StatusOK, map[string]string{"status": "pending_approval"})
}

// StopSiren handles POST /api/v1/machines/:id/stop-siren (company admin): queue a stop_siren
// command for ONE PC and wake it. The PC's DLP service stops the local tamper siren and snoozes
// it briefly. Reaches only a PC that can still talk to the server.
func (h *MachineHandler) StopSiren(c echo.Context) error {
	ctx := c.Request().Context()
	userID, _ := c.Get("user_id").(string)
	if h.access == nil {
		return apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	_, isAdmin, _, err := h.access.Check(ctx, userID)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !isAdmin {
		return apiErr(c, http.StatusForbidden, "Only the company admin can stop the siren")
	}
	id := c.Param("id")
	var exists bool
	if err := h.pool.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machines WHERE id=$1)`, id).Scan(&exists); err != nil || !exists {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	if err := h.queueStopSiren(ctx, id); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to queue stop siren: "+err.Error())
	}
	h.notify(id)
	return c.JSON(http.StatusOK, map[string]string{"status": "queued"})
}

// StopSirenAll handles POST /api/v1/machines/stop-siren-all (company admin): queue a stop_siren
// command for every PC seen in the last 2 minutes and wake each one.
func (h *MachineHandler) StopSirenAll(c echo.Context) error {
	ctx := c.Request().Context()
	userID, _ := c.Get("user_id").(string)
	if h.access == nil {
		return apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	_, isAdmin, _, err := h.access.Check(ctx, userID)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !isAdmin {
		return apiErr(c, http.StatusForbidden, "Only the company admin can stop the siren")
	}
	rows, err := h.pool.Query(ctx,
		`SELECT id FROM machines WHERE last_seen_at > NOW() - INTERVAL '2 minutes'`)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to list PCs")
	}
	var ids []string
	for rows.Next() {
		var id string
		if rows.Scan(&id) == nil {
			ids = append(ids, id)
		}
	}
	rows.Close()
	queued := 0
	for _, id := range ids {
		if h.queueStopSiren(ctx, id) == nil {
			h.notify(id)
			queued++
		}
	}
	return c.JSON(http.StatusOK, map[string]any{"status": "queued", "count": queued})
}

// queueStopSiren inserts one pending stop_siren command for a PC, unless one is already waiting.
func (h *MachineHandler) queueStopSiren(ctx context.Context, mid string) error {
	var pending bool
	_ = h.pool.QueryRow(ctx, `SELECT EXISTS(SELECT 1 FROM machine_commands
		WHERE machine_uuid=$1 AND kind='stop_siren' AND status IN ('pending','sent'))`, mid).Scan(&pending)
	if pending {
		return nil
	}
	_, err := h.pool.Exec(ctx,
		`INSERT INTO machine_commands (machine_uuid, kind, target_user) VALUES ($1, 'stop_siren', '')`, mid)
	return err
}

// userName returns a user's display name ("" when unknown) for request/approval records.
func (h *MachineHandler) userName(ctx context.Context, userID string) string {
	var name string
	_ = h.pool.QueryRow(ctx, `SELECT COALESCE(name,'') FROM users WHERE id=$1`, userID).Scan(&name)
	return name
}

// LocalUninstalled handles POST /api/v1/machines/self/uninstalled {by, how} (machine token).
// A Windows administrator removed the tracker on the PC itself (Control Panel). Recorded as a
// finished "uninstall" command (target_user = who did it) so the PC page shows "Removed on the
// PC by …", plus a live alert. The PC sends it just before its service is deleted.
func (h *MachineHandler) LocalUninstalled(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	var req struct {
		By  string `json:"by"`
		How string `json:"how"`
	}
	_ = c.Bind(&req)
	by := strings.TrimSpace(req.By)
	if by == "" {
		by = "an administrator"
	}
	if _, err := h.pool.Exec(ctx, `
		INSERT INTO machine_commands (machine_uuid, kind, target_user, status)
		VALUES ($1, 'uninstall', $2, 'applied')`, mid, clip("local:"+by, 120)); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to record the uninstall: "+err.Error())
	}
	// Any web "Remove tracker" still waiting is done too.
	_, _ = h.pool.Exec(ctx, `UPDATE machine_commands SET status='applied', updated_at=NOW()
		WHERE machine_uuid=$1 AND kind='uninstall' AND status IN ('pending','sent')`, mid)

	_, deviceMachineID, regMachineID := h.currentDevice(ctx, mid)
	machineID := deviceMachineID
	if machineID == "" {
		machineID = regMachineID
	}
	var host string
	_ = h.pool.QueryRow(ctx, `SELECT hostname FROM machines WHERE id=$1`, mid).Scan(&host)
	_, _ = h.pool.Exec(ctx, `
		INSERT INTO dlp_alerts (id, employee_id, machine_id, type, severity, action_taken, occurred_at, status, notes)
		VALUES (gen_random_uuid(), '', $1, 'tracker_uninstalled', 'high', 'alerted', NOW(), 'open', $2)`,
		machineID, clip(fmt.Sprintf("The tracker was uninstalled on %s by Windows administrator '%s' (Control Panel). Monitoring of this PC has stopped.", host, by), 1000))
	return c.JSON(http.StatusOK, map[string]bool{"ok": true})
}

// LoginCode handles POST /api/v1/machines/self/login-code {windowsSid}. Only the
// DlpService calls it, after reading the SID from the pipe caller's own process token.
func (h *MachineHandler) LoginCode(c echo.Context) error {
	ctx := c.Request().Context()
	mid := c.Get("machineUuid").(string)
	var req struct {
		WindowsSid string `json:"windowsSid"`
	}
	if err := c.Bind(&req); err != nil || strings.TrimSpace(req.WindowsSid) == "" {
		return apiErr(c, http.StatusBadRequest, "windowsSid is required")
	}
	var employeeID string
	err := h.pool.QueryRow(ctx, `
		SELECT a.employee_id FROM machine_assignments a
		JOIN employees e ON e.employee_id = a.employee_id AND e.deleted_at IS NULL
		WHERE a.machine_uuid = $1 AND a.windows_sid = $2 AND a.status = 'created'`,
		mid, strings.TrimSpace(req.WindowsSid)).Scan(&employeeID)
	if errors.Is(err, pgx.ErrNoRows) {
		return apiErr(c, http.StatusNotFound, "This Windows account is not assigned to an employee")
	}
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to look up the account")
	}
	if h.redis == nil {
		return apiErr(c, http.StatusServiceUnavailable, "Redis is not connected — automatic sign-in unavailable")
	}
	buf := make([]byte, 16)
	if _, err := rand.Read(buf); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to generate code")
	}
	secret := hex.EncodeToString(buf)
	if err := h.redis.StoreSecret(ctx, employeeID, secret); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to store code")
	}
	return c.JSON(http.StatusOK, map[string]string{"employeeId": employeeID, "secretKey": secret})
}

// ─── 3. Admin (web, JWT) ────────────────────────────────────────────────────

// List handles GET /api/v1/machines.
func (h *MachineHandler) List(c echo.Context) error {
	ctx := c.Request().Context()
	rows, err := h.pool.Query(ctx, `
		SELECT id, machine_id, hostname, ip_addresses, mac_address, os_name, os_version,
		       client_version, status, registered_at, last_seen_at,
		       hardware, local_accounts, admin_account, admin_protect, admin_status, pc_status, face_gate,
		       away_lock_sec, webcam_always_on, seat, room, floor, goodbye_at, goodbye_reason
		FROM machines ORDER BY lower(hostname), registered_at`)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to list PCs")
	}
	machines := []*machineView{}
	byID := map[string]*machineView{}
	for rows.Next() {
		m := &machineView{Assignments: []machineAssignmentView{}}
		var ips string
		var hw, accts, pcs []byte
		if err := rows.Scan(&m.ID, &m.MachineID, &m.Hostname, &ips, &m.MacAddress, &m.OsName,
			&m.OsVersion, &m.ClientVersion, &m.Status, &m.RegisteredAt, &m.LastSeenAt,
			&hw, &accts, &m.AdminAccount, &m.AdminProtect, &m.AdminStatus, &pcs, &m.FaceGate,
			&m.AwayLockSec, &m.WebcamAlways, &m.Seat, &m.Room, &m.Floor, &m.GoodbyeAt, &m.GoodbyeReason); err != nil {
			rows.Close()
			return apiErr(c, http.StatusInternalServerError, "Failed to read PCs")
		}
		m.IPAddresses = splitIPs(ips)
		m.Hardware, m.LocalAccounts, m.PcStatus = json.RawMessage(hw), json.RawMessage(accts), json.RawMessage(pcs)
		m.Online = time.Since(m.LastSeenAt) < 90*time.Second
		// Applying an update: it said goodbye "update" and has NOT synced since (it is between the
		// old tracker stopping and the new one checking in). Shown regardless of the 90 s online
		// window, so even a quick update is visible; clears the moment the PC syncs again (its
		// last_seen advances past the goodbye) or after 10 min. The goodbye sets last_seen = goodbye,
		// so a 2 s slack distinguishes "just said goodbye" from "has synced since".
		m.Updating = m.GoodbyeReason == "update" && m.GoodbyeAt != nil &&
			time.Since(*m.GoodbyeAt) < 10*time.Minute &&
			!m.LastSeenAt.After(m.GoodbyeAt.Add(2*time.Second))
		m.SupportsTrackingStop = versionAtLeast(m.ClientVersion, trackingStopMinVersion)
		machines = append(machines, m)
		byID[m.ID] = m
	}
	rows.Close()

	prows, err := h.pool.Query(ctx, `
		SELECT DISTINCT ON (machine_uuid) machine_uuid::text, target_user, status, error, updated_at
		FROM machine_commands WHERE kind = 'set_password'
		ORDER BY machine_uuid, created_at DESC`)
	if err == nil {
		for prows.Next() {
			var pmid string
			var ps machinePasswordStatus
			if prows.Scan(&pmid, &ps.User, &ps.Status, &ps.Error, &ps.UpdatedAt) == nil {
				if m := byID[pmid]; m != nil {
					cp := ps
					m.LastPassword = &cp
				}
			}
		}
		prows.Close()
	}

	urows, err := h.pool.Query(ctx, `
		SELECT DISTINCT ON (machine_uuid) machine_uuid::text, target_user, status, error, updated_at
		FROM machine_commands WHERE kind = 'uninstall'
		ORDER BY machine_uuid, created_at DESC`)
	if err == nil {
		for urows.Next() {
			var umid string
			var us machinePasswordStatus
			if urows.Scan(&umid, &us.User, &us.Status, &us.Error, &us.UpdatedAt) == nil {
				if m := byID[umid]; m != nil {
					// Reinstalled: the PC checked in again well after a finished removal, so the
					// tracker is back on it — do not keep showing "Tracker removed".
					if us.Status == "applied" && m.LastSeenAt.After(us.UpdatedAt.Add(2*time.Minute)) {
						continue
					}
					cp := us
					m.LastUninstall = &cp
				}
			}
		}
		urows.Close()
	}

	// Restrictions removal per assignment (migration 103) is projected here, in effect right now
	// only; pcTrackingStopped = the PC's own report (pcStatus.trackingStopped) that it applied it.
	arows, err := h.pool.Query(ctx, `
		SELECT a.machine_uuid, a.employee_id, COALESCE(e.name,''), a.windows_user, a.windows_sid,
		       CASE WHEN e.deleted_at IS NOT NULL AND a.status <> 'removed' THEN 'removing' ELSE a.status END,
		       a.last_error, a.updated_at,
		       `+trackingColsSQL+`,
		       jsonb_exists(COALESCE(m.pc_status->'trackingStopped', '[]'::jsonb), a.employee_id)
		FROM machine_assignments a
		JOIN machines m ON m.id = a.machine_uuid
		LEFT JOIN employees e ON e.employee_id = a.employee_id
		`+trackingUserJoinSQL+`
		WHERE a.status <> 'removed'
		ORDER BY a.created_at`)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to list assignments")
	}
	defer arows.Close()
	for arows.Next() {
		var mid string
		var a machineAssignmentView
		if err := arows.Scan(&mid, &a.EmployeeID, &a.EmployeeName, &a.WindowsUser, &a.WindowsSid,
			&a.Status, &a.LastError, &a.UpdatedAt,
			&a.TrackingStopped, &a.TrackingStoppedAt, &a.TrackingStoppedBy, &a.TrackingStoppedUntil,
			&a.PcTrackingStopped); err == nil {
			if a.Status == "removing" { // being removed from the PC: never shown as unrestricted
				a.TrackingStopped, a.TrackingStoppedAt, a.TrackingStoppedBy, a.TrackingStoppedUntil = false, nil, "", nil
			}
			if m := byID[mid]; m != nil {
				m.Assignments = append(m.Assignments, a)
			}
		}
	}
	return c.JSON(http.StatusOK, map[string]any{"machines": machines})
}

// Assign handles POST /api/v1/machines/:id/assignments {employeeId}.
func (h *MachineHandler) Assign(c echo.Context) error {
	var req struct {
		EmployeeID string `json:"employeeId"`
	}
	if err := c.Bind(&req); err != nil || strings.TrimSpace(req.EmployeeID) == "" {
		return apiErr(c, http.StatusBadRequest, "employeeId is required")
	}
	mid := c.Param("id")
	status, user, code, msg := h.assignEmployeeToMachine(c.Request().Context(), mid, strings.TrimSpace(req.EmployeeID))
	if code != 0 {
		return apiErr(c, code, msg)
	}
	h.notify(mid)
	out := map[string]string{"status": status}
	if user != "" {
		out["windowsUser"] = user
	}
	return c.JSON(http.StatusOK, out)
}

// assignEmployeeToMachine performs ONE PC↔employee assignment with all the Assign rules
// (stale-PC refusal, employee existence, same-shift-on-same-PC clash, revive-or-insert).
// It returns code==0 on success with a status ("assigned") and optional Windows user;
// otherwise an HTTP status code + message. It does NOT notify the PC — the caller does, so a
// bulk assign can notify each touched PC exactly once. Refuses a stale PC so employees are not
// parked on a row that only looked like the right IP before exclusive-IP claiming.
func (h *MachineHandler) assignEmployeeToMachine(ctx context.Context, mid, employeeID string) (status, user string, code int, msg string) {
	// Verify the PC exists. We no longer refuse a stale/offline PC: assignments are keyed on the
	// machine UUID (not its IP), so an assignment to a PC that is offline (e.g. mid-update) simply
	// stays pending and applies when the PC checks back in. Blocking on last-seen made bulk assign
	// fail for any fleet that goes "Updating"/offline during a rollout.
	var hostname string
	errSeen := h.pool.QueryRow(ctx, `SELECT hostname FROM machines WHERE id = $1`, mid).
		Scan(&hostname)
	if errors.Is(errSeen, pgx.ErrNoRows) {
		return "", "", http.StatusNotFound, "PC not found"
	}
	var name string
	err := h.pool.QueryRow(ctx,
		`SELECT name FROM employees WHERE employee_id = $1 AND deleted_at IS NULL`, employeeID).Scan(&name)
	if errors.Is(err, pgx.ErrNoRows) {
		return "", "", http.StatusNotFound, "Employee not found"
	}
	if err != nil {
		return "", "", http.StatusInternalServerError, "Failed to load employee"
	}
	// The same main shift is never held by two employees on the same PC.
	if conflict, cerr := repository.MainShiftPCConflictForNewMember(ctx, h.pool, employeeID, mid); cerr != nil {
		return "", "", http.StatusInternalServerError, cerr.Error()
	} else if conflict != "" {
		return "", "", http.StatusConflict, conflict
	}
	// Already assigned (or being removed) on this PC → bring it back instead of duplicating.
	tag, err := h.pool.Exec(ctx, `
		UPDATE machine_assignments SET status = CASE WHEN windows_sid <> '' THEN 'created' ELSE 'pending' END,
		       updated_at = NOW()
		WHERE machine_uuid = $1 AND employee_id = $2 AND status <> 'removed'`, mid, employeeID)
	if err != nil {
		return "", "", http.StatusInternalServerError, "Failed to assign: " + err.Error()
	}
	if tag.RowsAffected() > 0 {
		return "assigned", "", 0, ""
	}
	user, err = h.pickWindowsUser(ctx, mid, name, employeeID)
	if err != nil {
		return "", "", http.StatusInternalServerError, err.Error()
	}
	if _, err := h.pool.Exec(ctx, `
		INSERT INTO machine_assignments (machine_uuid, employee_id, windows_user)
		VALUES ($1, $2, $3)`, mid, employeeID, user); err != nil {
		return "", "", http.StatusInternalServerError, "Failed to assign: " + err.Error()
	}
	return "assigned", user, 0, ""
}

// BulkAssign handles POST /api/v1/machines/bulk-assign {pairs:[{machineId, employeeId}]}.
// Assigns many PC↔employee pairs in one request for test setup. Each pair runs through the
// same rules as Assign and is reported independently, so one clash (e.g. two testers sharing a
// shift on a PC) never blocks the rest. Each touched PC is notified once.
func (h *MachineHandler) BulkAssign(c echo.Context) error {
	ctx := c.Request().Context()
	var req struct {
		Pairs []struct {
			MachineID  string `json:"machineId"`
			EmployeeID string `json:"employeeId"`
		} `json:"pairs"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if len(req.Pairs) == 0 {
		return apiErr(c, http.StatusBadRequest, "No assignments were requested")
	}
	if len(req.Pairs) > 2000 {
		return apiErr(c, http.StatusBadRequest, "Too many assignments in one request (max 2000)")
	}
	type result struct {
		MachineID   string `json:"machineId"`
		EmployeeID  string `json:"employeeId"`
		Status      string `json:"status"` // assigned | failed
		WindowsUser string `json:"windowsUser,omitempty"`
		Error       string `json:"error,omitempty"`
	}
	results := make([]result, 0, len(req.Pairs))
	touched := map[string]bool{}
	assigned, failed := 0, 0
	seen := map[string]bool{} // de-duplicate repeated pairs within one request
	for _, p := range req.Pairs {
		mid := strings.TrimSpace(p.MachineID)
		eid := strings.TrimSpace(p.EmployeeID)
		r := result{MachineID: mid, EmployeeID: eid}
		if mid == "" || eid == "" {
			r.Status, r.Error = "failed", "machineId and employeeId are both required"
			failed++
			results = append(results, r)
			continue
		}
		if key := mid + "|" + eid; seen[key] {
			continue
		} else {
			seen[key] = true
		}
		status, user, code, msg := h.assignEmployeeToMachine(ctx, mid, eid)
		if code != 0 {
			r.Status, r.Error = "failed", msg
			failed++
		} else {
			r.Status, r.WindowsUser = status, user
			assigned++
			touched[mid] = true
		}
		results = append(results, r)
	}
	for mid := range touched {
		h.notify(mid)
	}
	return c.JSON(http.StatusOK, map[string]any{
		"assigned": assigned,
		"failed":   failed,
		"results":  results,
	})
}

// Unassign handles DELETE /api/v1/machines/:id/assignments/:employeeId. The PC disables the
// Windows account on its next sync (profile + files are kept). A "Remove restrictions" is reset,
// so a later re-assignment starts fully restricted.
func (h *MachineHandler) Unassign(c echo.Context) error {
	tag, err := h.pool.Exec(c.Request().Context(), `
		UPDATE machine_assignments
		SET status = CASE WHEN windows_sid = '' THEN 'removed' ELSE 'removing' END,
		    tracking_stopped = FALSE, tracking_stopped_at = NULL, tracking_stopped_by = '',
		    tracking_stopped_until = NULL, updated_at = NOW()
		WHERE machine_uuid = $1 AND employee_id = $2 AND status <> 'removed'`,
		c.Param("id"), c.Param("employeeId"))
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to remove: "+err.Error())
	}
	if tag.RowsAffected() == 0 {
		return apiErr(c, http.StatusNotFound, "Assignment not found")
	}
	if err := h.endTrackingOnMachine(c.Request().Context(), c.Param("id"), c.Param("employeeId")); err != nil {
		c.Logger().Errorf("end tracking after unassign: %v", err)
	}
	h.notify(c.Param("id"))
	return c.JSON(http.StatusOK, map[string]string{"status": "removing"})
}

// endTrackingOnMachine: an employee removed from a PC must stop being tracked there.
// Revokes their Alpha login(s) made on that PC, marks the machine record old, and — when
// they have no login left anywhere — sets them untracked / offline.
func (h *MachineHandler) endTrackingOnMachine(ctx context.Context, machineUUID, employeeID string) error {
	_, err := h.pool.Exec(ctx, `
		WITH revoked AS (
			UPDATE employee_devices d SET revoked_at = NOW()
			FROM machines m
			WHERE m.id = $1 AND d.employee_id = $2 AND d.revoked_at IS NULL
			  AND lower(d.device_name) = lower(m.hostname)
			RETURNING d.machine_id)
		UPDATE employee_machines em SET status = 'old', updated_at = NOW()
		WHERE em.employee_id = $2 AND em.machine_id IN (SELECT machine_id FROM revoked)`,
		machineUUID, employeeID)
	if err != nil {
		return err
	}
	_, err = h.pool.Exec(ctx, `
		UPDATE employees SET tracking_status = 'untracked', is_online = FALSE
		WHERE employee_id = $1
		  AND NOT EXISTS (SELECT 1 FROM employee_devices d WHERE d.employee_id = $1 AND d.revoked_at IS NULL)`,
		employeeID)
	return err
}

// Delete handles DELETE /api/v1/machines/:id (forget a PC; it must re-register).
func (h *MachineHandler) Delete(c echo.Context) error {
	tag, err := h.pool.Exec(c.Request().Context(), `DELETE FROM machines WHERE id = $1`, c.Param("id"))
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to delete PC")
	}
	if tag.RowsAffected() == 0 {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	h.events.broadcast(c.Param("id"))
	return c.NoContent(http.StatusNoContent)
}

// ─── Windows user name from the employee's name ─────────────────────────────

// windowsUserFromName follows local account rules: max 20 chars, none of "/\[]:;|=,+*?<>@,
// no control chars, not ending in a dot or space.
func windowsUserFromName(name, fallback string) string {
	var b strings.Builder
	for _, r := range strings.TrimSpace(name) {
		if unicode.IsControl(r) || strings.ContainsRune(`"/\[]:;|=,+*?<>@%`, r) {
			continue
		}
		b.WriteRune(r)
	}
	s := strings.Join(strings.Fields(b.String()), " ")
	if s == "" {
		s = fallback
	}
	return trimUser(s, 20)
}

func trimUser(s string, max int) string {
	r := []rune(s)
	if len(r) > max {
		r = r[:max]
	}
	return strings.TrimRight(string(r), ". ")
}

func (h *MachineHandler) pickWindowsUser(ctx context.Context, mid, name, employeeID string) (string, error) {
	base := windowsUserFromName(name, employeeID)
	for i := 1; i <= 50; i++ {
		cand := base
		if i > 1 {
			suffix := fmt.Sprintf(" %d", i)
			cand = trimUser(base, 20-len(suffix)) + suffix
		}
		var taken bool
		if err := h.pool.QueryRow(ctx, `
			SELECT EXISTS (SELECT 1 FROM machine_assignments
			               WHERE machine_uuid = $1 AND lower(windows_user) = lower($2) AND status <> 'removed')`,
			mid, cand).Scan(&taken); err != nil {
			return "", fmt.Errorf("check windows user: %w", err)
		}
		if !taken {
			return cand, nil
		}
	}
	return "", fmt.Errorf("no free Windows user name for %q", name)
}
