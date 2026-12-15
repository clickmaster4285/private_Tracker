package handlers

// Network Deploy: see every PC that is switched on in a subnet, everything we know about it, and
// install the tracker on it with one click.
//
// The admin types one or more networks (10.60.20.x, 10.60.20.0/24, 10.60.20.10-50, 10.60.20.11).
// The server pings and port-checks each address, asks each PC that answers for its NetBIOS name
// table (name, workgroup, MAC) and reads its own ARP cache for MACs. Only PCs that answered are
// returned. Each is matched against the `machines` table (every installed tracker registers its
// IP + version there) to add the tracker status, OS, hardware, seat and employees.
//
// Install: POST /install starts this server's own Windows installer on the PC over the network
// (PowerShell remoting, else remote management over DCOM) with an administrator account of that
// PC — typed by the admin or the OS Deployment admin account. The password is used once and never
// stored or logged. A one-line command for running by hand stays available.
//
// JWT, RBAC "os-deployment":
//	POST /api/v1/net-deploy/scan            {targets}                          → online PCs + details
//	GET  /api/v1/net-deploy/install-command                                    → command + link
//	POST /api/v1/net-deploy/install         {ip, hostname, user, password, useDeployAdmin} → job
//	GET  /api/v1/net-deploy/installs                                           → recent jobs

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"log"
	"net"
	"net/http"
	"net/netip"
	"sort"
	"strings"
	"sync"
	"time"

	"github.com/alpha-ai-tracker/server/internal/netdeploy"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

const netDeployPermission = "os-deployment"

// maxScanPerRequest keeps one scan responsive (about a /20). Larger asks are refused with a hint.
const maxScanPerRequest = 1024
const scanWorkers = 256 // a whole /24 in one round

// maxParallelInstalls bounds how many PCs are pushed to at once (each runs a PowerShell + a download).
const maxParallelInstalls = 10

// DeployAdminSource gives the OS Deployment admin account (may be nil).
type DeployAdminSource interface {
	AdminCredentials(ctx context.Context) (user, password string, err error)
}

type NetDeployHandler struct {
	pool       *pgxpool.Pool
	releases   *services.LocalReleaseService
	access     *services.AccessChecker
	publicURL  string // INSTANCE_PUBLIC_URL (used only for the manual command when set)
	serverPort int
	deployAdm  DeployAdminSource

	jobsMu  sync.Mutex
	jobs    map[string]*installJob
	running map[string]string // ip → job id while an install runs
	slots   chan struct{}
}

func NewNetDeployHandler(pool *pgxpool.Pool, releases *services.LocalReleaseService,
	access *services.AccessChecker, publicURL string, serverPort int, deployAdm DeployAdminSource) *NetDeployHandler {
	return &NetDeployHandler{
		pool:       pool,
		releases:   releases,
		access:     access,
		publicURL:  strings.TrimRight(strings.TrimSpace(publicURL), "/"),
		serverPort: serverPort,
		deployAdm:  deployAdm,
		jobs:       map[string]*installJob{},
		running:    map[string]string{},
		slots:      make(chan struct{}, maxParallelInstalls),
	}
}

func (h *NetDeployHandler) guard(c echo.Context) error {
	userID, _ := c.Get("user_id").(string)
	if h.access == nil {
		return apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	_, _, ok, err := h.access.Check(c.Request().Context(), userID, netDeployPermission)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !ok {
		return apiErr(c, http.StatusForbidden, "You do not have access to tracker deployment")
	}
	return nil
}

// ─── known trackers (from our own machines table) ────────────────────────────

type netDeployHardware struct {
	Manufacturer string `json:"manufacturer,omitempty"`
	Model        string `json:"model,omitempty"`
	Serial       string `json:"serial,omitempty"`
	CPU          string `json:"cpu,omitempty"`
	Cores        int    `json:"cores,omitempty"`
	RamMb        int    `json:"ramMb,omitempty"`
	DiskGb       int    `json:"diskGb,omitempty"`
	DiskFreeGb   int    `json:"diskFreeGb,omitempty"`
}

type knownPC struct {
	id         string // machines.id (PC page link)
	machineID  string
	hostname   string
	version    string // 3-part, e.g. "0.0.64"
	clientVer  string // as reported
	lastSeen   *time.Time
	mac        string
	osName     string
	osVersion  string
	hardware   netDeployHardware
	userAtScr  string
	seat       string
	room       string
	floor      string
	employees  []string
	allIPs     string
	registered *time.Time
}

// loadKnownByIP maps every live tracker's current IP(s) to its record. A tracker that registered
// with THIS server is in this table; one reporting to a different server never is.
func (h *NetDeployHandler) loadKnownByIP(ctx context.Context) (map[string]*knownPC, error) {
	rows, err := h.pool.Query(ctx, `
		SELECT m.id::text, m.machine_id, m.hostname, COALESCE(m.ip_addresses,''), COALESCE(m.client_version,''),
		       m.last_seen_at, m.registered_at, m.mac_address, m.os_name, m.os_version,
		       COALESCE(m.hardware, '{}'::jsonb)::text, COALESCE(m.pc_status->>'userAtScreen',''),
		       m.seat, m.room, m.floor,
		       COALESCE((SELECT array_agg(COALESCE(e.name, a.employee_id) ORDER BY e.name)
		                 FROM machine_assignments a LEFT JOIN employees e ON e.employee_id = a.employee_id
		                 WHERE a.machine_uuid = m.id AND a.status <> 'removed'), '{}')
		FROM machines m
		WHERE m.status <> 'deleted'`)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := map[string]*knownPC{}
	for rows.Next() {
		var rec knownPC
		var ips, ver, hw string
		var seen, reg *time.Time
		if err := rows.Scan(&rec.id, &rec.machineID, &rec.hostname, &ips, &ver, &seen, &reg, &rec.mac,
			&rec.osName, &rec.osVersion, &hw, &rec.userAtScr, &rec.seat, &rec.room, &rec.floor, &rec.employees); err != nil {
			return nil, err
		}
		rec.version = netdeploy.Version3(ver)
		rec.clientVer = ver
		rec.lastSeen, rec.registered = seen, reg
		rec.allIPs = ips
		_ = json.Unmarshal([]byte(hw), &rec.hardware)
		r := rec
		for _, ip := range strings.Split(ips, ",") {
			if ip = strings.TrimSpace(ip); ip != "" {
				// A newer last_seen wins if two rows claim one IP (an old swapped PC).
				if prev, ok := out[ip]; !ok || newer(seen, prev.lastSeen) {
					out[ip] = &r
				}
			}
		}
	}
	return out, rows.Err()
}

func newer(a, b *time.Time) bool {
	if a == nil {
		return false
	}
	if b == nil {
		return true
	}
	return a.After(*b)
}

func (h *NetDeployHandler) latestWindows() (version string, assetID int64, name string) {
	if h.releases == nil {
		return "", 0, ""
	}
	rel, err := h.releases.ListReleases()
	if err != nil || rel == nil {
		return "", 0, ""
	}
	for _, r := range rel.Releases {
		for _, a := range r.Assets {
			if a.Platform == "windows" {
				return services.VersionFromInstallerName(a.Name), a.ID, a.Name
			}
		}
	}
	return "", 0, ""
}

// ─── scan ────────────────────────────────────────────────────────────────────

type scanTracker struct {
	MachineUUID  string             `json:"machineUuid"`
	OSName       string             `json:"osName"`
	OSVersion    string             `json:"osVersion"`
	Hardware     *netDeployHardware `json:"hardware,omitempty"`
	UserAtScreen string             `json:"userAtScreen"`
	Seat         string             `json:"seat"`
	Room         string             `json:"room"`
	Floor        string             `json:"floor"`
	Employees    []string           `json:"employees"`
	AllIPs       []string           `json:"allIps"`
	Registered   *time.Time         `json:"registeredAt,omitempty"`
}

type scanResultRow struct {
	IP         string `json:"ip"`
	Reachable  bool   `json:"reachable"`
	PingMs     int    `json:"pingMs"`
	OpenPorts  []int  `json:"openPorts"`
	RemoteFile bool   `json:"fileSharing"` // port 445 answers
	WinRM      bool   `json:"winrm"`       // 5985 answers (PowerShell remoting)
	RemoteMgmt bool   `json:"remoteMgmt"`  // 135 answers (Windows remote management)
	RDP        bool   `json:"rdp"`         // 3389 answers
	CanPush    bool   `json:"canPush"`     // WinRM or remote management answers
	Hostname   string `json:"hostname"`
	DNSName    string `json:"dnsName"`
	NetBIOS    string `json:"netbiosName"`
	Workgroup  string `json:"workgroup"`
	MAC        string `json:"mac"`
	NBUser     string `json:"netbiosUser"`
	// NetworkOnly: the PC answered only ARP (its firewall drops ping and every port). It is on and
	// connected, but nothing can be read from it or pushed to it until the firewall allows it.
	NetworkOnly bool `json:"networkOnly"`
	IsServer    bool `json:"isServer"` // one of this server's own addresses
	// Tracker status: up_to_date | outdated | installed_unknown | not_tracked
	Status       string       `json:"status"`
	Installed    bool         `json:"installed"`
	Version      string       `json:"version"`
	LatestKnown  string       `json:"latestKnown"`
	NeedsInstall bool         `json:"needsInstall"`
	LastSeen     *time.Time   `json:"lastSeen,omitempty"`
	Tracker      *scanTracker `json:"tracker,omitempty"`
}

type scanRequest struct {
	Targets string `json:"targets"`
}

type scanResponse struct {
	Latest  string          `json:"latestVersion"`
	Scanned int             `json:"scanned"`
	Online  int             `json:"online"`
	Rows    []scanResultRow `json:"rows"`
}

// ownAddresses is every IPv4 address of this server (so the scan can label the server itself).
func ownAddresses() map[string]bool {
	res := map[string]bool{}
	addrs, err := net.InterfaceAddrs()
	if err != nil {
		return res
	}
	for _, a := range addrs {
		if ipn, ok := a.(*net.IPNet); ok && ipn.IP.To4() != nil {
			res[ipn.IP.To4().String()] = true
		}
	}
	return res
}

func hasPort(ports []int, p int) bool {
	for _, x := range ports {
		if x == p {
			return true
		}
	}
	return false
}

// Scan handles POST /net-deploy/scan. Only addresses where a PC answered are returned.
func (h *NetDeployHandler) Scan(c echo.Context) error {
	if err := h.guard(c); err != nil {
		return err
	}
	var body scanRequest
	if err := c.Bind(&body); err != nil {
		return apiErr(c, http.StatusBadRequest, "Could not read the request")
	}
	ips, err := netdeploy.ParseTargets(body.Targets)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, err.Error())
	}
	if len(ips) > maxScanPerRequest {
		return apiErr(c, http.StatusBadRequest,
			fmt.Sprintf("That is %d addresses. Scan at most %d at a time — narrow the range (for example one /24 like 10.60.20.x).", len(ips), maxScanPerRequest))
	}

	ctx := c.Request().Context()
	known, err := h.loadKnownByIP(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not read installed trackers")
	}
	latest, _, _ := h.latestWindows()

	own := ownAddresses()
	var (
		mu     sync.Mutex
		rows   []scanResultRow
		silent []netip.Addr // nothing answered: switched off, or a firewall that drops everything
	)
	build := func(r netdeploy.ProbeResult) scanResultRow {
		row := scanResultRow{
			IP:          r.IP.String(),
			Reachable:   true,
			PingMs:      r.PingMs,
			OpenPorts:   r.OpenPorts,
			RemoteFile:  r.RemoteReady(),
			WinRM:       hasPort(r.OpenPorts, 5985),
			RemoteMgmt:  hasPort(r.OpenPorts, 135),
			RDP:         hasPort(r.OpenPorts, 3389),
			Hostname:    r.Hostname,
			NetBIOS:     r.NetBIOS.Name,
			Workgroup:   r.NetBIOS.Workgroup,
			MAC:         r.NetBIOS.MAC,
			NBUser:      r.NetBIOS.User,
			LatestKnown: latest,
		}
		if row.OpenPorts == nil {
			row.OpenPorts = []int{}
		}
		if r.Hostname != r.NetBIOS.Name {
			row.DNSName = r.Hostname
		}
		row.CanPush = row.WinRM || row.RemoteMgmt
		if rec, ok := known[row.IP]; ok {
			row.Installed = true
			row.Version = rec.version
			row.LastSeen = rec.lastSeen
			if row.Hostname == "" {
				row.Hostname = rec.hostname
			}
			if row.MAC == "" {
				row.MAC = rec.mac
			}
			t := &scanTracker{
				MachineUUID: rec.id, OSName: rec.osName, OSVersion: rec.osVersion,
				UserAtScreen: rec.userAtScr, Seat: rec.seat, Room: rec.room, Floor: rec.floor,
				Employees: rec.employees, Registered: rec.registered, AllIPs: []string{},
			}
			if t.Employees == nil {
				t.Employees = []string{}
			}
			for _, ip := range strings.Split(rec.allIPs, ",") {
				if ip = strings.TrimSpace(ip); ip != "" {
					t.AllIPs = append(t.AllIPs, ip)
				}
			}
			if rec.hardware != (netDeployHardware{}) {
				hw := rec.hardware
				t.Hardware = &hw
			}
			row.Tracker = t
			switch {
			case rec.version == "":
				row.Status = "installed_unknown"
				row.NeedsInstall = latest != ""
			case latest != "" && services.CompareVersions(rec.version, latest) < 0:
				row.Status = "outdated"
				row.NeedsInstall = true
			default:
				row.Status = "up_to_date"
			}
		} else {
			// A PC is on but our server has no tracker for this IP: either no tracker, or one
			// reporting to a different server. Either way this server would (re)install it.
			row.Status = "not_tracked"
			row.NeedsInstall = latest != ""
		}
		row.IsServer = own[row.IP]
		return row
	}

	netdeploy.Scan(ctx, ips, scanWorkers, func(r netdeploy.ProbeResult) {
		mu.Lock()
		defer mu.Unlock()
		if !r.Reachable {
			silent = append(silent, r.IP)
			return
		}
		rows = append(rows, build(r))
	})

	// A PC whose firewall drops ping and every port still answers ARP on the server's own
	// network. The scan just sent traffic to every address, so a "Reachable" neighbour among the
	// silent addresses is a PC that is switched on and connected.
	if len(silent) > 0 && ctx.Err() == nil {
		if neigh := netdeploy.ReachableNeighbors(ctx); len(neigh) > 0 {
			for _, ip := range silent {
				mac, ok := neigh[ip.String()]
				if !ok {
					continue
				}
				row := build(netdeploy.ProbeResult{IP: ip, Reachable: true, PingMs: -1})
				row.NetworkOnly = true
				row.MAC = mac
				rows = append(rows, row)
			}
		}
	}

	// The probes filled the ARP cache: MACs for PCs on the server's own subnets.
	if len(rows) > 0 {
		arp := netdeploy.ARPTable(ctx)
		for i := range rows {
			if rows[i].MAC == "" {
				rows[i].MAC = arp[rows[i].IP]
			}
		}
	}

	sort.Slice(rows, func(i, j int) bool {
		ai, _ := netip.ParseAddr(rows[i].IP)
		aj, _ := netip.ParseAddr(rows[j].IP)
		return netdeploy.IPNumber(ai) < netdeploy.IPNumber(aj)
	})
	if rows == nil {
		rows = []scanResultRow{}
	}
	return c.JSON(http.StatusOK, scanResponse{Latest: latest, Scanned: len(ips), Online: len(rows), Rows: rows})
}

// ─── install command (manual) ─────────────────────────────────────────────────

type installCommandResponse struct {
	Version     string `json:"version"`
	DownloadURL string `json:"downloadUrl"`
	Available   bool   `json:"available"`
	PowerShell  string `json:"powershell"` // run on the target PC (elevated)
	RunOnPC     string `json:"runOnPc"`    // short human instruction
	Note        string `json:"note"`
	// Remote install
	DeployAdminUser  string `json:"deployAdminUser"`  // OS Deployment admin account ("" = none)
	DeployAdminReady bool   `json:"deployAdminReady"` // its password is set
}

// InstallCommand handles GET /net-deploy/install-command. It returns a self-contained
// PowerShell line that downloads this server's current Windows installer and runs it silently,
// replacing any older tracker, plus what the remote install can use.
func (h *NetDeployHandler) InstallCommand(c echo.Context) error {
	if err := h.guard(c); err != nil {
		return err
	}
	resp := installCommandResponse{}
	if h.deployAdm != nil {
		if u, p, err := h.deployAdm.AdminCredentials(c.Request().Context()); err == nil {
			resp.DeployAdminUser, resp.DeployAdminReady = u, p != ""
		}
	}
	version, assetID, _ := h.latestWindows()
	if assetID == 0 {
		resp.Note = "No Windows installer is published on this server yet. Drop the installer into the server's setup folder (RELEASES_DIR), then reload."
		return c.JSON(http.StatusOK, resp)
	}
	base := h.publicURL
	if base == "" {
		base = "http://" + c.Request().Host
	}
	url := fmt.Sprintf("%s/api/v1/downloads/%d", base, assetID)
	resp.Version, resp.DownloadURL, resp.Available = version, url, true
	resp.PowerShell = fmt.Sprintf(`$u='%s'; $f="$env:TEMP\AlphaTrackerSetup.exe"; `+
		`Invoke-WebRequest -Uri $u -OutFile $f -UseBasicParsing; `+
		`Start-Process -FilePath $f -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Verb RunAs -Wait`, url)
	resp.RunOnPC = "Open PowerShell as administrator on the PC and paste this line. It downloads this server's installer and installs (or replaces) the tracker silently."
	resp.Note = "The same line updates a PC that already has an older tracker."
	return c.JSON(http.StatusOK, resp)
}

// ─── remote install ───────────────────────────────────────────────────────────

type installJob struct {
	ID         string     `json:"id"`
	IP         string     `json:"ip"`
	Hostname   string     `json:"hostname"`
	Status     string     `json:"status"` // queued | running | done | failed
	Method     string     `json:"method"`
	Message    string     `json:"message"`
	Version    string     `json:"version"`
	StartedBy  string     `json:"-"`
	StartedAt  time.Time  `json:"startedAt"`
	FinishedAt *time.Time `json:"finishedAt,omitempty"`
}

type installRequest struct {
	IP             string `json:"ip"`
	Hostname       string `json:"hostname"`
	User           string `json:"user"`
	Password       string `json:"password"`
	UseDeployAdmin bool   `json:"useDeployAdmin"`
}

func newJobID() string {
	b := make([]byte, 8)
	_, _ = rand.Read(b)
	return hex.EncodeToString(b)
}

// Install handles POST /net-deploy/install: push the tracker to one PC. Returns the job at once;
// GET /installs reports progress.
func (h *NetDeployHandler) Install(c echo.Context) error {
	if err := h.guard(c); err != nil {
		return err
	}
	var req installRequest
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Could not read the request")
	}
	ip, err := netip.ParseAddr(strings.TrimSpace(req.IP))
	if err != nil || !ip.Is4() || !ip.IsPrivate() {
		return apiErr(c, http.StatusBadRequest, "Give the PC's office (private) IPv4 address")
	}
	ctx := c.Request().Context()

	user, pass := strings.TrimSpace(req.User), req.Password
	if req.UseDeployAdmin {
		if h.deployAdm == nil {
			return apiErr(c, http.StatusBadRequest, "OS Deployment is not set up on this server")
		}
		u, p, err := h.deployAdm.AdminCredentials(ctx)
		if err != nil || u == "" || p == "" {
			return apiErr(c, http.StatusBadRequest, "The OS Deployment admin account has no password set. Type an administrator account instead.")
		}
		user, pass = u, p
	}
	if user == "" || pass == "" {
		return apiErr(c, http.StatusBadRequest, "Type the user name and password of an administrator on that PC")
	}

	version, assetID, _ := h.latestWindows()
	if assetID == 0 {
		return apiErr(c, http.StatusConflict, "No Windows installer is published on this server yet")
	}
	srvAddr, err := netdeploy.ServerAddressFor(ip)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "This server has no route to "+ip.String())
	}
	port := h.serverPort
	if port == 0 {
		port = 8000
	}
	downloadURL := fmt.Sprintf("http://%s:%d/api/v1/downloads/%d", srvAddr, port, assetID)

	// Ports decide the transport; probe once more so a stale page cannot pick a dead path.
	pr := netdeploy.Probe(ctx, ip)
	if !pr.Reachable {
		return apiErr(c, http.StatusConflict, "That PC does not answer any more — is it switched on?")
	}
	winrm, dcom := hasPort(pr.OpenPorts, 5985), hasPort(pr.OpenPorts, 135)
	if !winrm && !dcom {
		return apiErr(c, http.StatusConflict,
			"That PC does not accept remote management (ports 5985 and 135 are closed by its firewall). Use the install command on the PC instead.")
	}
	hostname := strings.TrimSpace(req.Hostname)
	if pr.NetBIOS.Name != "" {
		hostname = pr.NetBIOS.Name
	}

	h.jobsMu.Lock()
	if id, busy := h.running[ip.String()]; busy {
		job := *h.jobs[id]
		h.jobsMu.Unlock()
		return c.JSON(http.StatusOK, job)
	}
	userID, _ := c.Get("user_id").(string)
	job := &installJob{ID: newJobID(), IP: ip.String(), Hostname: hostname, Status: "queued",
		Version: version, StartedBy: userID, StartedAt: time.Now()}
	h.jobs[job.ID] = job
	h.running[job.IP] = job.ID
	h.pruneJobsLocked()
	snapshot := *job
	h.jobsMu.Unlock()

	log.Printf("[net-deploy] install %s on %s (%s) requested by user %s, account %q",
		version, job.IP, hostname, userID, user)

	go func() {
		h.slots <- struct{}{}
		defer func() { <-h.slots }()
		h.setJob(job.ID, func(j *installJob) { j.Status = "running" })
		res := netdeploy.RemoteInstall(context.Background(), netdeploy.InstallRequest{
			IP: ip, Hostname: hostname, User: user, Password: pass,
			DownloadURL: downloadURL, UseWinRM: winrm, UseDCOM: dcom,
		})
		now := time.Now()
		h.setJob(job.ID, func(j *installJob) {
			j.Method, j.Message, j.FinishedAt = res.Method, res.Message, &now
			if res.Method != "" {
				j.Status = "done"
				j.Message = "Installed. The PC shows up as tracked within a minute; scan again to see it."
			} else {
				j.Status = "failed"
			}
		})
		h.jobsMu.Lock()
		delete(h.running, job.IP)
		h.jobsMu.Unlock()
		log.Printf("[net-deploy] install on %s: method=%q ok=%v %s", job.IP, res.Method, res.Method != "", res.Message)
	}()
	return c.JSON(http.StatusAccepted, snapshot)
}

func (h *NetDeployHandler) setJob(id string, f func(*installJob)) {
	h.jobsMu.Lock()
	defer h.jobsMu.Unlock()
	if j, ok := h.jobs[id]; ok {
		f(j)
	}
}

// pruneJobsLocked drops finished jobs older than 24 h.
func (h *NetDeployHandler) pruneJobsLocked() {
	cut := time.Now().Add(-24 * time.Hour)
	for id, j := range h.jobs {
		if j.FinishedAt != nil && j.FinishedAt.Before(cut) {
			delete(h.jobs, id)
		}
	}
}

// Installs handles GET /net-deploy/installs: the newest job per PC (last 24 h).
func (h *NetDeployHandler) Installs(c echo.Context) error {
	if err := h.guard(c); err != nil {
		return err
	}
	h.jobsMu.Lock()
	latest := map[string]installJob{}
	for _, j := range h.jobs {
		if prev, ok := latest[j.IP]; !ok || j.StartedAt.After(prev.StartedAt) {
			latest[j.IP] = *j
		}
	}
	h.jobsMu.Unlock()
	out := make([]installJob, 0, len(latest))
	for _, j := range latest {
		out = append(out, j)
	}
	sort.Slice(out, func(i, j int) bool { return out[i].StartedAt.After(out[j].StartedAt) })
	return c.JSON(http.StatusOK, map[string]any{"installs": out})
}
