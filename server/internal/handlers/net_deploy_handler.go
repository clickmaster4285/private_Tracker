package handlers

// Network Deploy: see every PC on a subnet and whether the tracker is installed there.
//
// The admin types one or more networks (10.60.20.x, 10.60.20.0/24, 10.60.20.10-50, 10.60.20.11).
// The server pings and port-checks each address to learn which PCs are on, then matches the live
// PCs against its own `machines` table (every installed tracker registers its IP + version here)
// to say, per PC: up to date / outdated / tracker on another server or none / unreachable.
//
// Installing is NOT a server push: for each PC that needs the tracker the page shows a one-line
// command + a download link from this server that the admin runs on that PC (through their own
// admin tooling, Remote Desktop, or the USB/link they already use). The same command replaces an
// older tracker. There is no remote-code path into the PCs from here.
//
// JWT, RBAC "os-deployment":
//	POST /api/v1/net-deploy/scan            {targets} → per-PC status
//	GET  /api/v1/net-deploy/install-command          → the command + download link + latest version

import (
	"context"
	"fmt"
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
const scanWorkers = 100

type NetDeployHandler struct {
	pool      *pgxpool.Pool
	releases  *services.LocalReleaseService
	access    *services.AccessChecker
	publicURL string // address PCs download the installer from (INSTANCE_PUBLIC_URL)
}

func NewNetDeployHandler(pool *pgxpool.Pool, releases *services.LocalReleaseService,
	access *services.AccessChecker, publicURL string) *NetDeployHandler {
	return &NetDeployHandler{
		pool:      pool,
		releases:  releases,
		access:    access,
		publicURL: strings.TrimRight(strings.TrimSpace(publicURL), "/"),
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

type knownPC struct {
	hostname  string
	version   string // 3-part, e.g. "0.0.64"
	lastSeen  *time.Time
	machineID string
}

// loadKnownByIP maps every live tracker's current IP(s) to its record. A tracker that registered
// with THIS server is in this table; one reporting to a different server never is.
func (h *NetDeployHandler) loadKnownByIP(ctx context.Context) (map[string]knownPC, error) {
	rows, err := h.pool.Query(ctx, `
		SELECT machine_id, hostname, COALESCE(ip_addresses,''), COALESCE(client_version,''), last_seen_at
		FROM machines
		WHERE status <> 'deleted'`)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := map[string]knownPC{}
	for rows.Next() {
		var mid, host, ips, ver string
		var seen *time.Time
		if err := rows.Scan(&mid, &host, &ips, &ver, &seen); err != nil {
			return nil, err
		}
		rec := knownPC{hostname: host, version: netdeploy.Version3(ver), lastSeen: seen, machineID: mid}
		for _, ip := range strings.Split(ips, ",") {
			if ip = strings.TrimSpace(ip); ip != "" {
				// A newer last_seen wins if two rows claim one IP (an old swapped PC).
				if prev, ok := out[ip]; !ok || newer(seen, prev.lastSeen) {
					out[ip] = rec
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

type scanResultRow struct {
	IP         string `json:"ip"`
	Reachable  bool   `json:"reachable"`
	PingMs     int    `json:"pingMs"`
	OpenPorts  string `json:"openPorts"`
	RemoteFile bool   `json:"fileSharing"` // port 445 answers
	Hostname   string `json:"hostname"`
	// Tracker status: up_to_date | outdated | installed_unknown | not_tracked | offline
	Status       string     `json:"status"`
	Installed    bool       `json:"installed"`   // present in our machines table on this IP
	Version      string     `json:"version"`     // from our table ("" = not ours / unknown)
	LatestKnown  string     `json:"latestKnown"` // newest Windows build on this server
	NeedsInstall bool       `json:"needsInstall"`
	LastSeen     *time.Time `json:"lastSeen,omitempty"`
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

// Scan handles POST /net-deploy/scan.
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

	var (
		mu   sync.Mutex
		rows []scanResultRow
	)
	netdeploy.Scan(ctx, ips, scanWorkers, func(r netdeploy.ProbeResult) {
		row := scanResultRow{
			IP:          r.IP.String(),
			Reachable:   r.Reachable,
			PingMs:      r.PingMs,
			OpenPorts:   r.PortsText(),
			RemoteFile:  r.RemoteReady(),
			Hostname:    r.Hostname,
			LatestKnown: latest,
		}
		rec, isKnown := known[row.IP]
		switch {
		case isKnown:
			row.Installed = true
			row.Version = rec.version
			row.LastSeen = rec.lastSeen
			if row.Hostname == "" {
				row.Hostname = rec.hostname
			}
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
		case r.Reachable:
			// A PC is on but our server has no tracker for this IP: either no tracker, or one
			// reporting to a different server. Either way this server would (re)install it.
			row.Status = "not_tracked"
			row.NeedsInstall = latest != ""
		default:
			row.Status = "offline"
		}
		mu.Lock()
		rows = append(rows, row)
		mu.Unlock()
	})

	sort.Slice(rows, func(i, j int) bool {
		ai, _ := netip.ParseAddr(rows[i].IP)
		aj, _ := netip.ParseAddr(rows[j].IP)
		return netdeploy.IPNumber(ai) < netdeploy.IPNumber(aj)
	})
	online := 0
	for _, r := range rows {
		if r.Reachable {
			online++
		}
	}
	return c.JSON(http.StatusOK, scanResponse{Latest: latest, Scanned: len(rows), Online: online, Rows: rows})
}

// ─── install command ──────────────────────────────────────────────────────────

type installCommandResponse struct {
	Version     string `json:"version"`
	DownloadURL string `json:"downloadUrl"`
	Available   bool   `json:"available"`
	PowerShell  string `json:"powershell"` // run on the target PC (elevated)
	RunOnPC     string `json:"runOnPc"`    // short human instruction
	Note        string `json:"note"`
}

// InstallCommand handles GET /net-deploy/install-command. It returns a self-contained
// PowerShell line that downloads this server's current Windows installer and runs it silently,
// replacing any older tracker. The admin runs it on the PC (elevated) through their own tooling.
func (h *NetDeployHandler) InstallCommand(c echo.Context) error {
	if err := h.guard(c); err != nil {
		return err
	}
	version, assetID, _ := h.latestWindows()
	if assetID == 0 {
		return c.JSON(http.StatusOK, installCommandResponse{
			Available: false,
			Note:      "No Windows installer is published on this server yet. Drop the installer into the server's setup folder (RELEASES_DIR), then reload.",
		})
	}
	base := h.publicURL
	if base == "" {
		base = "http://" + c.Request().Host
	}
	url := fmt.Sprintf("%s/api/v1/downloads/%d", base, assetID)
	ps := fmt.Sprintf(`$u='%s'; $f="$env:TEMP\AlphaTrackerSetup.exe"; `+
		`Invoke-WebRequest -Uri $u -OutFile $f -UseBasicParsing; `+
		`Start-Process -FilePath $f -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Verb RunAs -Wait`, url)
	return c.JSON(http.StatusOK, installCommandResponse{
		Version:     version,
		DownloadURL: url,
		Available:   true,
		PowerShell:  ps,
		RunOnPC:     "Open PowerShell as administrator on the PC and paste this line. It downloads this server's installer and installs (or replaces) the tracker silently.",
		Note:        "The same line updates a PC that already has an older tracker.",
	})
}
