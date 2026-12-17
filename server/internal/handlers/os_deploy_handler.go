package handlers

// OS Deployment (migration 112): new PCs with an empty disk network-boot from this server and get
// Windows + the Alpha tracker installed with no questions.
//
//	PC firmware ──DHCP (PXEClient)──► internal/pxe ProxyDHCP: decide()  (records the PC as "waiting")
//	           ◄─ boot file ─────────  snponly.efi / undionly.kpxe over TFTP
//	iPXE ──HTTP GET /pxe/boot.ipxe──► waiting:  "approve me on the web" screen, re-asks every 15 s
//	                                  approved: wimboot + Windows Setup boot.wim + our scripts
//	WinPE ── \\server\share (SMB, read-only) ──► Windows Setup with autounattend.xml
//	Windows ──GET /pxe/r/:token, /pxe/tracker/:token──► status + silent tracker install
//
// Safety: PCs the tracker already knows (machines / device_hardware_info MAC) and ignored /
// finished PCs never get an answer, so they start from their own disk. Only PCs an admin
// approved on /os-deployment receive the installer, and every installer file URL carries a
// per-install random token.
//
// Public (iPXE / WinPE / new Windows cannot log in):
//	GET /api/v1/pxe/boot.ipxe          GET /api/v1/pxe/f/:token/:name
//	GET /api/v1/pxe/r/:token           GET /api/v1/pxe/tracker/:token
// JWT (RBAC "os-deployment"):
//	GET /os-deploy/overview, PUT /os-deploy/settings, GET /os-deploy/pcs,
//	POST /os-deploy/pcs/install|ignore|wake, PATCH|DELETE /os-deploy/pcs/:id

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/alpha-ai-tracker/server/internal/config"
	"github.com/alpha-ai-tracker/server/internal/facecrypto"
	"github.com/alpha-ai-tracker/server/internal/pxe"
	"github.com/alpha-ai-tracker/server/internal/services"
	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/labstack/echo/v4"
)

const osDeployPermission = "os-deployment"

var (
	macHexRe      = regexp.MustCompile(`[^0-9a-f]`)
	hostnameRe    = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9-]{0,14}$`)
	// A "standard" computer name (letters, digits, hyphen): Windows takes it as both its network
	// (DNS) name and its NetBIOS name, up to 63 characters. Any other name is still accepted —
	// see computerNameError — and is stored as the NetBIOS name only.
	computerNameRe = regexp.MustCompile(`^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$`)
	adminUserRe   = regexp.MustCompile(`^[A-Za-z0-9._-]{1,20}$`)
	deployTokenRe = regexp.MustCompile(`^[0-9a-f]{32}$`)
	stageRank     = map[string]int{"dhcp": 1, "tftp": 2, "ipxe": 3, "winpe": 4, "windows": 5, "tracker": 6}
)

// OSDeployHandler serves the network-boot flow and the /os-deployment admin API.
type OSDeployHandler struct {
	pool     *pgxpool.Pool
	cfg      config.OSDeployConfig
	key      []byte
	access   *services.AccessChecker
	releases *services.LocalReleaseService
	// notifyPC wakes a registered machine's /self/wait (MachineHandler.Notify).
	notifyPC func(machineUUID string)

	mu       sync.Mutex
	dhcpErr  string
	tftpErr  string
	dhcpUp   bool
	tftpUp   bool
	tftpMACs map[string]string        // client IP → last MAC seen in DHCP (TFTP stage tracking)
	boot     map[string]*bootProgress // client IP → live boot-image download (TFTP), in memory only
}

// SetNotifyPC wires the machine long-poll wake used after queuing apply_identity.
func (h *OSDeployHandler) SetNotifyPC(fn func(machineUUID string)) { h.notifyPC = fn }

// bootProgress is the live state of a PC's boot-image download over TFTP.
type bootProgress struct {
	File        string
	Sent, Total int64
	State       string // running | done | stopped
	At          time.Time
}

func NewOSDeployHandler(pool *pgxpool.Pool, cfg config.OSDeployConfig, credentialKey string,
	access *services.AccessChecker, releases *services.LocalReleaseService) (*OSDeployHandler, error) {
	key, err := facecrypto.KeyFromSecret(credentialKey)
	if err != nil {
		return nil, fmt.Errorf("os deploy credential key: %w", err)
	}
	for _, d := range []*string{&cfg.BootDir, &cfg.SourceDir, &cfg.TFTPDir, &cfg.DriversDir} {
		if abs, err := filepath.Abs(*d); err == nil {
			*d = abs
		}
	}
	return &OSDeployHandler{pool: pool, cfg: cfg, key: key, access: access, releases: releases,
		tftpMACs: map[string]string{}, boot: map[string]*bootProgress{}}, nil
}

func normMAC(s string) string {
	m := macHexRe.ReplaceAllString(strings.ToLower(s), "")
	if len(m) != 12 {
		return ""
	}
	return m
}

func prettyMAC(m string) string {
	if len(m) != 12 {
		return m
	}
	parts := make([]string, 6)
	for i := range parts {
		parts[i] = strings.ToUpper(m[i*2 : i*2+2])
	}
	return strings.Join(parts, "-")
}

func newDeployToken() string {
	b := make([]byte, 16)
	_, _ = rand.Read(b)
	return hex.EncodeToString(b)
}

// ─── Listeners ──────────────────────────────────────────────────────────────

// Start opens the DHCP-proxy and TFTP ports when PXE_ENABLED=true. Errors (port taken, not
// administrator) are logged and shown on the web page; the API itself keeps running.
func (h *OSDeployHandler) Start(ctx context.Context) {
	if !h.cfg.Enabled {
		log.Printf("[os-deploy] network boot listeners off (PXE_ENABLED=false)")
		return
	}
	ip := net.ParseIP(h.cfg.ServerIP).To4()
	if ip == nil {
		h.setErr(true, "PXE_SERVER_IP is not set to this server's IPv4 address")
		h.setErr(false, "PXE_SERVER_IP is not set")
		log.Printf("[os-deploy] PXE_SERVER_IP missing / invalid (%q) — network boot not started", h.cfg.ServerIP)
		return
	}
	d := &pxe.ProxyDHCP{ServerIP: ip, Decide: h.decide}
	go func() {
		h.setUp(true, true)
		log.Printf("[os-deploy] PXE proxyDHCP on %s:67/4011", ip)
		if err := d.Run(ctx); err != nil {
			h.setUp(true, false)
			h.setErr(true, err.Error())
			log.Printf("[os-deploy] proxyDHCP stopped: %v", err)
		}
	}()
	allowed := map[string]bool{}
	for _, f := range []string{h.cfg.UEFIBootFile, h.cfg.BIOSBootFile, "ipxe.efi", "snponly.efi", "undionly.kpxe"} {
		if f != "" {
			allowed[strings.ToLower(f)] = true
		}
	}
	t := &pxe.TFTP{BindIP: ip.String(), Dir: h.cfg.BootDir, Root: h.cfg.TFTPDir, Allowed: allowed, OnServe: h.onTFTP,
		OnProgress: h.onTFTPProgress}
	go func() {
		h.setUp(false, true)
		log.Printf("[os-deploy] TFTP on %s:69 from %s", ip, h.cfg.BootDir)
		if err := t.Run(ctx); err != nil {
			h.setUp(false, false)
			h.setErr(false, err.Error())
			log.Printf("[os-deploy] TFTP stopped: %v", err)
		}
	}()
}

func (h *OSDeployHandler) setErr(dhcp bool, msg string) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if dhcp {
		h.dhcpErr = msg
	} else {
		h.tftpErr = msg
	}
}

func (h *OSDeployHandler) setUp(dhcp, up bool) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if dhcp {
		h.dhcpUp = up
	} else {
		h.tftpUp = up
	}
}

func (h *OSDeployHandler) onTFTP(remote *net.UDPAddr, file string) {
	// The firmware has no IP in the DHCP request, so match by "most recent PC that asked".
	h.mu.Lock()
	mac := h.tftpMACs["last"]
	h.mu.Unlock()
	if mac != "" {
		ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		defer cancel()
		h.advanceStage(ctx, mac, "tftp", remote.IP.String())
	}
}

// onTFTPProgress keeps the live boot-image download state per PC (big files only: boot.wim).
// A download that stops part-way is also saved as the PC's last error, so the page says what to do.
func (h *OSDeployHandler) onTFTPProgress(remote *net.UDPAddr, file string, sent, total int64, state string) {
	if total < 8<<20 {
		return // boot manager, BCD, fonts: too small to matter
	}
	ip := remote.IP.String()
	h.mu.Lock()
	prev := h.boot[ip]
	h.boot[ip] = &bootProgress{File: file, Sent: sent, Total: total, State: state, At: time.Now()}
	h.mu.Unlock()
	if state == "running" && prev != nil && prev.State == "running" {
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	switch state {
	case "running": // a new download started: clear an earlier "stopped" message
		_, _ = h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET last_error = '', last_seen_at = NOW(), updated_at = NOW()
			WHERE ip = $1 AND status IN ('waiting', 'approved') AND last_error LIKE 'Boot download stopped%'`, ip)
	case "stopped":
		pct := sent * 100 / total
		log.Printf("[os-deploy] boot download to %s stopped at %d%% (%s)", ip, pct, file)
		_, _ = h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET last_error = $2, updated_at = NOW()
			WHERE ip = $1 AND status IN ('waiting', 'approved')`, ip,
			fmt.Sprintf("Boot download stopped at %d%%. Restart the PC and choose network boot (F12).", pct))
	}
}

// protectedMAC: a PC the tracker already knows is never network-installed — unless an admin
// explicitly clicked "Install again" for it (status approved, not auto-approved).
func (h *OSDeployHandler) protectedMAC(ctx context.Context, mac string) bool {
	if !h.isTrackedMAC(ctx, mac) {
		return false
	}
	var adminApproved bool
	_ = h.pool.QueryRow(ctx, `SELECT EXISTS (SELECT 1 FROM os_deploy_pcs
		WHERE mac = $1 AND status IN ('approved', 'installing') AND NOT auto_approved AND approved_by IS NOT NULL)`, mac).Scan(&adminApproved)
	return !adminApproved
}

// isTrackedMAC: the tracker already knows this network card → it is an employee PC, never touch it.
func (h *OSDeployHandler) isTrackedMAC(ctx context.Context, mac string) bool {
	var known bool
	err := h.pool.QueryRow(ctx, `SELECT
		EXISTS (SELECT 1 FROM machines
		         WHERE regexp_replace(lower(mac_address), '[^0-9a-f]', '', 'g') LIKE '%' || $1 || '%')
		OR EXISTS (SELECT 1 FROM device_hardware_info
		         WHERE regexp_replace(lower(mac_address), '[^0-9a-f]', '', 'g') LIKE '%' || $1 || '%')`,
		mac).Scan(&known)
	if err != nil {
		log.Printf("[os-deploy] tracked-MAC check failed: %v", err)
		return true // fail safe: do not answer
	}
	return known
}

func (h *OSDeployHandler) networkBootOn(ctx context.Context) bool {
	var on bool
	if err := h.pool.QueryRow(ctx, `SELECT enabled FROM os_deploy_settings WHERE id = 1`).Scan(&on); err != nil {
		return false
	}
	return on
}

// decide is called for every PXE DHCP packet.
func (h *OSDeployHandler) decide(ctx context.Context, c pxe.Client) string {
	if c.MAC == "" || !h.networkBootOn(ctx) || h.protectedMAC(ctx, c.MAC) {
		return ""
	}
	var status, disk string
	err := h.pool.QueryRow(ctx, `INSERT INTO os_deploy_pcs (mac, platform) VALUES ($1, $2)
		ON CONFLICT (mac) DO UPDATE SET last_seen_at = NOW(), updated_at = NOW(), boot_seen = TRUE,
		    platform = CASE WHEN EXCLUDED.platform <> '' THEN EXCLUDED.platform ELSE os_deploy_pcs.platform END
		RETURNING status, disk_state`, c.MAC, c.Platform()).Scan(&status, &disk)
	if err != nil {
		log.Printf("[os-deploy] record %s: %v", c.MAC, err)
		return ""
	}
	if status == "installing" {
		// Windows Setup started but the PC is network-booting again 30+ minutes later and Windows
		// never reported starting: the install broke (power, network, server outage). Start over.
		// A PC whose Windows started (status windows_ready / installed) is never served again.
		tag, err := h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET status = 'approved', token = $2,
			last_error = 'Install restarted automatically: the previous attempt did not finish', updated_at = NOW()
			WHERE mac = $1 AND status = 'installing' AND stage IN ('dhcp', 'tftp', 'ipxe', 'winpe')
			  AND install_started_at < NOW() - INTERVAL '30 minutes'`, c.MAC, newDeployToken())
		if err == nil && tag.RowsAffected() == 1 {
			log.Printf("[os-deploy] %s: previous install did not finish, starting again", prettyMAC(c.MAC))
			status = "approved"
		}
	}
	if status != "waiting" && status != "approved" {
		return "" // installing / finished / ignored / failed → boot from the disk
	}
	if status == "waiting" && disk == "data" {
		return "" // a disk that already has data starts normally until an admin approves it
	}
	if c.IsIPXE {
		return h.cfg.HTTPBase + "/api/v1/pxe/boot.ipxe"
	}
	h.mu.Lock()
	h.tftpMACs["last"] = c.MAC
	h.mu.Unlock()
	switch c.Arch {
	case 0:
		return h.cfg.BIOSBootFile
	case 7, 9:
		if h.cfg.UEFIMode != "ipxe" {
			return "bootmgfw.efi" // Microsoft-signed: works with Secure Boot on
		}
		return h.cfg.UEFIBootFile
	default:
		return "" // 32-bit / ARM firmware: not supported
	}
}

func (h *OSDeployHandler) advanceStage(ctx context.Context, mac, stage, ip string) {
	r := stageRank[stage]
	_, _ = h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET
		stage = CASE WHEN (CASE stage WHEN 'dhcp' THEN 1 WHEN 'tftp' THEN 2 WHEN 'ipxe' THEN 3
		                    WHEN 'winpe' THEN 4 WHEN 'windows' THEN 5 ELSE 6 END) < $2 THEN $3 ELSE stage END,
		ip = CASE WHEN $4 <> '' THEN $4 ELSE ip END,
		last_seen_at = NOW(), updated_at = NOW()
		WHERE mac = $1`, mac, r, stage, ip)
}

// ─── iPXE script ────────────────────────────────────────────────────────────

func ipxeText(c echo.Context, body string) error {
	return c.Blob(http.StatusOK, "text/plain; charset=utf-8", []byte("#!ipxe\n"+body))
}

const ipxeBootDisk = `echo Starting from the disk...
iseq ${platform} efi && exit 1 ||
sanboot --no-describe --drive 0x80 || exit 1
`

// BootScript handles GET /api/v1/pxe/boot.ipxe.
func (h *OSDeployHandler) BootScript(c echo.Context) error {
	base := h.cfg.HTTPBase
	mac := normMAC(c.QueryParam("mac"))
	if mac == "" {
		// First call: ask iPXE to send its MAC and hardware details.
		return ipxeText(c, "chain --replace --autofree "+base+"/api/v1/pxe/boot.ipxe?mac=${netX/mac:hexhyp}"+
			"&platform=${platform}&ip=${netX/ip}&mf=${manufacturer:uristring}&product=${product:uristring}"+
			"&serial=${serial:uristring}\n")
	}
	ctx := c.Request().Context()
	if !h.networkBootOn(ctx) || h.protectedMAC(ctx, mac) {
		return ipxeText(c, ipxeBootDisk)
	}
	platform := c.QueryParam("platform")
	if platform != "efi" && platform != "pcbios" {
		platform = ""
	}
	clip := func(s string) string {
		s = strings.TrimSpace(s)
		if len(s) > 100 {
			s = s[:100]
		}
		return s
	}
	var status, token, ip string
	err := h.pool.QueryRow(ctx, `INSERT INTO os_deploy_pcs (mac, platform, manufacturer, product, serial, ip, stage)
		VALUES ($1, $2, $3, $4, $5, $6, 'ipxe')
		ON CONFLICT (mac) DO UPDATE SET
		    platform = CASE WHEN EXCLUDED.platform <> '' THEN EXCLUDED.platform ELSE os_deploy_pcs.platform END,
		    manufacturer = CASE WHEN EXCLUDED.manufacturer <> '' THEN EXCLUDED.manufacturer ELSE os_deploy_pcs.manufacturer END,
		    product = CASE WHEN EXCLUDED.product <> '' THEN EXCLUDED.product ELSE os_deploy_pcs.product END,
		    serial = CASE WHEN EXCLUDED.serial <> '' THEN EXCLUDED.serial ELSE os_deploy_pcs.serial END,
		    ip = CASE WHEN EXCLUDED.ip <> '' THEN EXCLUDED.ip ELSE os_deploy_pcs.ip END,
		    stage = CASE WHEN os_deploy_pcs.stage IN ('dhcp', 'tftp') THEN 'ipxe' ELSE os_deploy_pcs.stage END,
		    last_seen_at = NOW(), updated_at = NOW()
		RETURNING status, token, ip`,
		mac, platform, clip(c.QueryParam("mf")), clip(c.QueryParam("product")), clip(c.QueryParam("serial")),
		clip(c.QueryParam("ip"))).Scan(&status, &token, &ip)
	if err != nil {
		log.Printf("[os-deploy] boot.ipxe %s: %v", mac, err)
		return ipxeText(c, "echo Alpha server error, retrying...\nsleep 10\nchain --replace --autofree "+base+"/api/v1/pxe/boot.ipxe\n")
	}
	self := base + "/api/v1/pxe/boot.ipxe?" + c.QueryString()
	switch status {
	case "waiting":
		return ipxeText(c, fmt.Sprintf(`:again
echo
echo ================================================================
echo   Alpha AI Tracker - OS Deployment
echo   This PC (MAC %s, IP %s) is waiting.
echo   Open the Alpha web page: Device Specs - OS Deployment,
echo   select this PC and click "Install Windows".
echo ================================================================
prompt --key s --timeout 15000 Checking again in 15 s. Press S to start from the disk instead. && goto disk ||
chain --replace --autofree %s || goto again
:disk
%s`, prettyMAC(mac), ip, self, ipxeBootDisk))
	case "approved":
		if !deployTokenRe.MatchString(token) {
			return ipxeText(c, ipxeBootDisk)
		}
		f := base + "/api/v1/pxe/f/" + token + "/"
		return ipxeText(c, fmt.Sprintf(`:start
echo Alpha AI Tracker: installing Windows on this PC (MAC %[1]s)...
kernel %[2]swimboot gui || goto failed
initrd %[2]swinpeshl.ini winpeshl.ini || goto failed
initrd %[2]sinstall.cmd install.cmd || goto failed
initrd %[2]sautounattend.xml autounattend.xml || goto failed
initrd %[2]sSetupComplete.cmd SetupComplete.cmd || goto failed
initrd %[2]sBCD BCD || goto failed
initrd %[2]sboot.sdi boot.sdi || goto failed
initrd %[2]sboot.wim boot.wim || goto failed
boot || goto failed
:failed
echo Download failed. Trying again in 15 seconds...
sleep 15
chain --replace --autofree %[3]s || goto failed
`, prettyMAC(mac), f, self))
	default:
		return ipxeText(c, ipxeBootDisk)
	}
}

// ─── Files for an approved PC ───────────────────────────────────────────────

type deployRow struct {
	ID       int64
	MAC      string
	Platform string
	Hostname string
	Status   string
	Token    string
	StaticIP string
}

func (h *OSDeployHandler) rowByToken(ctx context.Context, token string) (*deployRow, error) {
	if !deployTokenRe.MatchString(token) {
		return nil, pgx.ErrNoRows
	}
	var r deployRow
	err := h.pool.QueryRow(ctx, `SELECT id, mac, platform, hostname, status, token, static_ip FROM os_deploy_pcs WHERE token = $1`,
		token).Scan(&r.ID, &r.MAC, &r.Platform, &r.Hostname, &r.Status, &r.Token, &r.StaticIP)
	if err != nil {
		return nil, err
	}
	return &r, nil
}

// firstExisting returns the first path that exists (case variants of an extracted ISO).
func firstExisting(paths ...string) string {
	for _, p := range paths {
		if st, err := os.Stat(p); err == nil && !st.IsDir() {
			return p
		}
	}
	return ""
}

func (h *OSDeployHandler) sourceFile(name string) string {
	s := h.cfg.SourceDir
	switch name {
	case "BCD":
		return firstExisting(filepath.Join(s, "boot", "bcd"), filepath.Join(s, "boot", "BCD"),
			filepath.Join(s, "efi", "microsoft", "boot", "bcd"))
	case "boot.sdi":
		return firstExisting(filepath.Join(s, "boot", "boot.sdi"), filepath.Join(s, "efi", "microsoft", "boot", "boot.sdi"))
	case "boot.wim":
		return firstExisting(filepath.Join(s, "sources", "boot.wim"))
	case "wimboot":
		return firstExisting(filepath.Join(h.cfg.BootDir, "wimboot"))
	}
	return ""
}

// computerNameError says why Windows cannot store hn as a computer name, or "" when it can.
// Nothing is refused for style: brackets, underscores, dots etc. are fine. Only what Windows
// itself can never hold is refused, so the admin hears it here and not as a failed rename on the PC.
func computerNameError(hn string) string {
	if hn == "" {
		return ""
	}
	if len(hn) > 63 {
		return "Computer name: at most 63 characters"
	}
	for _, r := range hn {
		if r <= ' ' || r == 0x7f || strings.ContainsRune(`"/\[]:|<>+=;,?*`, r) {
			return `Computer name: Windows does not allow spaces or any of " / \ [ ] : | < > + = ; , ? *`
		}
	}
	if !standardComputerName(hn) && len([]rune(hn)) > 15 {
		return "Computer name: a name with special characters can be at most 15 characters (Windows limit)"
	}
	return ""
}

// standardComputerName: letters, digits and hyphens only, not all digits.
func standardComputerName(hn string) bool {
	return computerNameRe.MatchString(hn) && strings.Trim(hn, "0123456789") != ""
}

// setupComputerName is the name written into the Windows Setup answer file. Setup stops with an
// error on a non-standard name, so such a name goes in without its special characters; the exact
// name is then set by SetupComplete.cmd (netbiosNameFor).
func setupComputerName(prefix, hostname, mac string) string {
	if hostname == "" || standardComputerName(hostname) {
		return computerName(prefix, hostname, mac)
	}
	safe := strings.Trim(regexp.MustCompile(`[^A-Za-z0-9-]`).ReplaceAllString(hostname, ""), "-")
	if !standardComputerName(safe) {
		return computerName(prefix, "", mac)
	}
	return safe
}

// netbiosNameFor returns the exact name SetupComplete.cmd must set, or "" for a standard name
// (Setup already set it).
func netbiosNameFor(hostname string) string {
	if hostname == "" || standardComputerName(hostname) {
		return ""
	}
	return hostname
}

func computerName(prefix, hostname, mac string) string {
	if hostname != "" {
		return hostname
	}
	n := strings.ToUpper(prefix) + "-" + strings.ToUpper(mac[len(mac)-6:])
	if len(n) > 15 {
		n = n[:15]
	}
	return strings.Trim(n, "-")
}

// countingWriter detects a complete download of boot.wim.
type countingWriter struct {
	http.ResponseWriter
	n int64
}

func (w *countingWriter) Write(b []byte) (int, error) {
	n, err := w.ResponseWriter.Write(b)
	w.n += int64(n)
	return n, err
}

// File handles GET /api/v1/pxe/f/:token/:name.
func (h *OSDeployHandler) File(c echo.Context) error {
	ctx := c.Request().Context()
	row, err := h.rowByToken(ctx, c.Param("token"))
	if err != nil || (row.Status != "approved" && row.Status != "installing") {
		return c.NoContent(http.StatusNotFound)
	}
	name := c.Param("name")
	switch name {
	case "winpeshl.ini":
		return c.Blob(http.StatusOK, "text/plain", []byte(winpeshlIni))
	case "install.cmd":
		if !strings.HasPrefix(c.Request().UserAgent(), "iPXE") {
			_, _ = h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET status = 'installing', stage = 'winpe',
				install_started_at = NOW(), last_error = '', updated_at = NOW()
				WHERE id = $1 AND status = 'approved'`, row.ID)
		}
		return c.Blob(http.StatusOK, "text/plain", []byte(renderInstallCmd(h.cfg.SMBShare, h.cfg.SMBUser, h.cfg.SMBPassword, h.driverPackages())))
	case "SetupComplete.cmd":
		var sn *staticNet
		if row.StaticIP != "" {
			s, err := h.loadSettings(ctx)
			if err != nil {
				return c.NoContent(http.StatusInternalServerError)
			}
			sn = &staticNet{MAC: prettyMAC(row.MAC), IP: row.StaticIP, Prefix: s.StaticPrefix, Gateway: s.StaticGateway}
			if s.StaticDNS != "" {
				sn.DNS = strings.Split(s.StaticDNS, ",")
			}
		}
		return c.Blob(http.StatusOK, "text/plain", []byte(renderSetupComplete(h.cfg.HTTPBase, row.Token, sn, h.driverPackages(), netbiosNameFor(row.Hostname))))
	case "autounattend.xml":
		s, err := h.loadSettings(ctx)
		if err != nil {
			return c.NoContent(http.StatusInternalServerError)
		}
		pass, err := h.adminPassword(ctx)
		if err != nil || pass == "" {
			return c.NoContent(http.StatusServiceUnavailable)
		}
		key := h.keyForInstall(ctx, row.ID) // the PC's own key, or the next free one from the pool
		if key == "" {
			key = s.ProductKey
		}
		if key == "" {
			key = genericKeys[strings.ToLower(s.Edition)]
		}
		xmlText, err := renderUnattend(unattendData{
			UEFI: row.Platform != "pcbios", Edition: s.Edition, ProductKey: key,
			ComputerName: setupComputerName(s.ComputerPrefix, row.Hostname, row.MAC), TimeZone: s.TimeZone,
			AdminUser: s.AdminUser, AdminPass: pass, Language: h.cfg.Language,
		})
		if err != nil {
			return c.NoContent(http.StatusInternalServerError)
		}
		return c.Blob(http.StatusOK, "application/xml", []byte(xmlText))
	case "BCD", "boot.sdi", "boot.wim", "wimboot":
		p := h.sourceFile(name)
		if p == "" {
			log.Printf("[os-deploy] %s missing (source %s, boot %s)", name, h.cfg.SourceDir, h.cfg.BootDir)
			return c.NoContent(http.StatusNotFound)
		}
		f, err := os.Open(p)
		if err != nil {
			return c.NoContent(http.StatusNotFound)
		}
		defer f.Close()
		st, _ := f.Stat()
		if name == "wimboot" {
			h.advanceStage(ctx, row.MAC, "ipxe", "")
		}
		cw := &countingWriter{ResponseWriter: c.Response().Writer}
		c.Response().Header().Set("Content-Type", "application/octet-stream")
		http.ServeContent(cw, c.Request(), name, st.ModTime(), f)
		if name == "boot.wim" && c.Request().Header.Get("Range") == "" && cw.n == st.Size() {
			// The PC has everything it needs: from now on it boots from its disk.
			bg, cancel := context.WithTimeout(context.Background(), 5*time.Second)
			defer cancel()
			_, _ = h.pool.Exec(bg, `UPDATE os_deploy_pcs SET status = 'installing', stage = 'winpe',
				install_started_at = NOW(), last_error = '', updated_at = NOW()
				WHERE id = $1 AND status = 'approved'`, row.ID)
		}
		return nil
	}
	return c.NoContent(http.StatusNotFound)
}

// Report handles GET /api/v1/pxe/r/:token?status=windows_ready|installed|failed&host=&msg=.
func (h *OSDeployHandler) Report(c echo.Context) error {
	ctx := c.Request().Context()
	row, err := h.rowByToken(ctx, c.Param("token"))
	if err != nil || row.Status == "ignored" {
		return c.NoContent(http.StatusNotFound)
	}
	status := c.QueryParam("status")
	if status == "drivers" {
		return h.reportDrivers(c, row)
	}
	stage := map[string]string{"windows_ready": "windows", "installed": "tracker", "failed": ""}
	st, ok := stage[status]
	if !ok {
		return c.NoContent(http.StatusBadRequest)
	}
	msg := c.QueryParam("msg")
	if len(msg) > 300 {
		msg = msg[:300]
	}
	host := c.QueryParam("host")
	if !hostnameRe.MatchString(host) {
		host = ""
	}
	ip, _, _ := net.SplitHostPort(c.Request().RemoteAddr)
	_, err = h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET
		status = $2,
		stage = CASE WHEN $3 <> '' THEN $3 ELSE stage END,
		last_error = CASE WHEN $2 = 'failed' THEN $4 ELSE '' END,
		installed_at = CASE WHEN $2 = 'installed' THEN NOW() ELSE installed_at END,
		hostname = CASE WHEN $5 <> '' AND hostname = '' THEN $5 ELSE hostname END,
		ip = CASE WHEN $6 <> '' THEN $6 ELSE ip END,
		last_seen_at = NOW(), updated_at = NOW()
		WHERE id = $1`, row.ID, status, st, msg, host, ip)
	if err != nil {
		return c.NoContent(http.StatusInternalServerError)
	}
	return c.String(http.StatusOK, "ok")
}

// Tracker handles GET /api/v1/pxe/tracker/:token — the newest Windows installer in RELEASES_DIR.
func (h *OSDeployHandler) Tracker(c echo.Context) error {
	ctx := c.Request().Context()
	row, err := h.rowByToken(ctx, c.Param("token"))
	if err != nil || row.Status == "ignored" {
		return c.NoContent(http.StatusNotFound)
	}
	p, name := h.latestTrackerInstaller()
	if p == "" {
		return c.NoContent(http.StatusNotFound)
	}
	c.Response().Header().Set("Content-Disposition", `attachment; filename="`+name+`"`)
	return c.File(p)
}

func (h *OSDeployHandler) latestTrackerInstaller() (path, name string) {
	if h.releases == nil {
		return "", ""
	}
	rel, err := h.releases.ListReleases()
	if err != nil {
		return "", ""
	}
	for _, r := range rel.Releases {
		for _, a := range r.Assets {
			if a.Platform != "windows" {
				continue
			}
			if la, err := h.releases.LookupAsset(a.ID); err == nil {
				return la.Path, la.Name
			}
		}
	}
	return "", ""
}

// ─── Settings ───────────────────────────────────────────────────────────────

type osDeploySettings struct {
	Enabled        bool       `json:"enabled"`
	AdminUser      string     `json:"adminUser"`
	HasPassword    bool       `json:"hasPassword"`
	ComputerPrefix string     `json:"computerPrefix"`
	Edition        string     `json:"edition"`
	ProductKey     string     `json:"productKey"`
	TimeZone       string     `json:"timeZone"`
	AutoUntil      *time.Time `json:"autoInstallUntil"`
	UpdatedAt      time.Time  `json:"updatedAt"`
	StaticPrefix   int        `json:"staticPrefix"`  // subnet prefix for static IPs (24 = 255.255.255.0)
	StaticGateway  string     `json:"staticGateway"` // "" = no default gateway (office LAN without internet)
	StaticDNS      string     `json:"staticDns"`     // comma-separated, "" = none
}

// autoAlways is stored as auto_install_until for "always on" (no expiry).
var autoAlways = time.Date(9999, 12, 31, 0, 0, 0, 0, time.UTC)

func (s osDeploySettings) autoActive() bool {
	return s.AutoUntil != nil && s.AutoUntil.After(time.Now())
}

func (h *OSDeployHandler) loadSettings(ctx context.Context) (osDeploySettings, error) {
	var s osDeploySettings
	err := h.pool.QueryRow(ctx, `SELECT enabled, admin_user, admin_password IS NOT NULL, computer_prefix,
		edition, product_key, timezone, auto_install_until, updated_at, static_prefix, static_gateway, static_dns
		FROM os_deploy_settings WHERE id = 1`).
		Scan(&s.Enabled, &s.AdminUser, &s.HasPassword, &s.ComputerPrefix, &s.Edition, &s.ProductKey, &s.TimeZone,
			&s.AutoUntil, &s.UpdatedAt, &s.StaticPrefix, &s.StaticGateway, &s.StaticDNS)
	if errors.Is(err, pgx.ErrNoRows) {
		if _, e := h.pool.Exec(ctx, `INSERT INTO os_deploy_settings (id) VALUES (1) ON CONFLICT DO NOTHING`); e != nil {
			return s, e
		}
		return h.loadSettings(ctx)
	}
	return s, err
}

func (h *OSDeployHandler) adminPassword(ctx context.Context) (string, error) {
	var ct, nonce []byte
	if err := h.pool.QueryRow(ctx, `SELECT admin_password, admin_nonce FROM os_deploy_settings WHERE id = 1`).
		Scan(&ct, &nonce); err != nil {
		return "", err
	}
	if ct == nil {
		return "", nil
	}
	plain, err := facecrypto.Decrypt(h.key, ct, nonce)
	return string(plain), err
}

// AdminCredentials returns the local administrator OS Deployment creates on every PC it installs
// ("" password = not set). Network Deploy offers it for the remote tracker install.
func (h *OSDeployHandler) AdminCredentials(ctx context.Context) (user, password string, err error) {
	s, err := h.loadSettings(ctx)
	if err != nil {
		return "", "", err
	}
	pass, err := h.adminPassword(ctx)
	if err != nil {
		return "", "", err
	}
	return s.AdminUser, pass, nil
}

func (h *OSDeployHandler) allowed(c echo.Context) error {
	userID, _ := c.Get("user_id").(string)
	if h.access == nil {
		return apiErr(c, http.StatusInternalServerError, "Access check not configured")
	}
	_, _, ok, err := h.access.Check(c.Request().Context(), userID, osDeployPermission)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Access check failed")
	}
	if !ok {
		return apiErr(c, http.StatusForbidden, "You do not have access to OS Deployment")
	}
	return nil
}

// PutSettings handles PUT /api/v1/os-deploy/settings (partial).
func (h *OSDeployHandler) PutSettings(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	var req struct {
		Enabled        *bool   `json:"enabled"`
		AdminUser      *string `json:"adminUser"`
		AdminPassword  *string `json:"adminPassword"`
		ComputerPrefix *string `json:"computerPrefix"`
		Edition        *string `json:"edition"`
		ProductKey     *string `json:"productKey"`
		TimeZone       *string `json:"timeZone"`
		AutoHours      *int    `json:"autoInstallHours"` // 0 = off, 1..24 = auto-install empty disks for N hours, -1 = always
		StaticPrefix   *int    `json:"staticPrefix"`
		StaticGateway  *string `json:"staticGateway"`
		StaticDNS      *string `json:"staticDns"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	s, err := h.loadSettings(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load settings")
	}
	if req.Enabled != nil {
		s.Enabled = *req.Enabled
	}
	if req.AdminUser != nil {
		v := strings.TrimSpace(*req.AdminUser)
		if !adminUserRe.MatchString(v) || strings.EqualFold(v, "administrator") || strings.EqualFold(v, "guest") {
			return apiErr(c, http.StatusBadRequest, "Admin account name: 1–20 letters, digits, . _ - (not Administrator / Guest)")
		}
		s.AdminUser = v
	}
	if req.ComputerPrefix != nil {
		v := strings.ToUpper(strings.TrimSpace(*req.ComputerPrefix))
		if !regexp.MustCompile(`^[A-Z0-9]{1,8}$`).MatchString(v) {
			return apiErr(c, http.StatusBadRequest, "Computer name prefix: 1–8 letters or digits")
		}
		s.ComputerPrefix = v
	}
	if req.Edition != nil {
		v := strings.TrimSpace(*req.Edition)
		if v == "" || len(v) > 60 || strings.ContainsAny(v, "<>&\"\r\n") {
			return apiErr(c, http.StatusBadRequest, "Enter the Windows edition name exactly as in the ISO, e.g. Windows 11 Pro")
		}
		s.Edition = v
	}
	if req.ProductKey != nil {
		v := strings.ToUpper(strings.TrimSpace(*req.ProductKey))
		if v != "" && !regexp.MustCompile(`^([A-Z0-9]{5}-){4}[A-Z0-9]{5}$`).MatchString(v) {
			return apiErr(c, http.StatusBadRequest, "Product key must look like XXXXX-XXXXX-XXXXX-XXXXX-XXXXX (or leave it empty)")
		}
		s.ProductKey = v
	}
	if req.TimeZone != nil {
		v := strings.TrimSpace(*req.TimeZone)
		if v == "" || len(v) > 80 || strings.ContainsAny(v, "<>&\"\r\n") {
			return apiErr(c, http.StatusBadRequest, "Enter a Windows time zone name, e.g. Pakistan Standard Time")
		}
		s.TimeZone = v
	}
	if req.StaticPrefix != nil {
		if *req.StaticPrefix < 8 || *req.StaticPrefix > 30 {
			return apiErr(c, http.StatusBadRequest, "Subnet prefix must be 8 to 30 (24 = 255.255.255.0)")
		}
		s.StaticPrefix = *req.StaticPrefix
	}
	if req.StaticGateway != nil {
		v := strings.TrimSpace(*req.StaticGateway)
		if v != "" {
			ip := net.ParseIP(v).To4()
			if ip == nil {
				return apiErr(c, http.StatusBadRequest, "Gateway must be an IPv4 address (or empty for none)")
			}
			v = ip.String()
		}
		s.StaticGateway = v
	}
	if req.StaticDNS != nil {
		out := []string{}
		for _, part := range strings.FieldsFunc(*req.StaticDNS, func(r rune) bool { return r == ',' || r == ' ' || r == ';' }) {
			ip := net.ParseIP(part).To4()
			if ip == nil {
				return apiErr(c, http.StatusBadRequest, "DNS servers: IPv4 addresses separated by commas (or empty)")
			}
			out = append(out, ip.String())
		}
		if len(out) > 3 {
			return apiErr(c, http.StatusBadRequest, "At most 3 DNS servers")
		}
		s.StaticDNS = strings.Join(out, ",")
	}
	setAuto := false
	var autoUntil *time.Time
	if req.AutoHours != nil {
		if *req.AutoHours < -1 || *req.AutoHours > 24 {
			return apiErr(c, http.StatusBadRequest, "Auto-install time must be 0 to 24 hours, or always")
		}
		setAuto = true
		if *req.AutoHours != 0 {
			if !s.HasPassword && (req.AdminPassword == nil || *req.AdminPassword == "") {
				return apiErr(c, http.StatusBadRequest, "Set the admin password in Settings first")
			}
			t := time.Now().Add(time.Duration(*req.AutoHours) * time.Hour)
			if *req.AutoHours == -1 {
				t = autoAlways // stays on until an admin turns it off
			}
			autoUntil = &t
		}
	}
	var ct, nonce []byte
	setPassword := false
	if req.AdminPassword != nil && *req.AdminPassword != "" {
		p := *req.AdminPassword
		if len(p) < 8 || len(p) > 64 || strings.ContainsAny(p, "\r\n") {
			return apiErr(c, http.StatusBadRequest, "Admin password must be 8 to 64 characters")
		}
		if ct, nonce, err = facecrypto.Encrypt(h.key, []byte(p)); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to protect the password")
		}
		setPassword = true
	}
	userID, _ := c.Get("user_id").(string)
	var by *string
	if userID != "" {
		by = &userID
	}
	_, err = h.pool.Exec(ctx, `UPDATE os_deploy_settings SET enabled=$1, admin_user=$2, computer_prefix=$3,
		edition=$4, product_key=$5, timezone=$6, updated_at=NOW(), updated_by=$7::uuid,
		admin_password = CASE WHEN $8 THEN $9 ELSE admin_password END,
		admin_nonce = CASE WHEN $8 THEN $10 ELSE admin_nonce END,
		auto_install_until = CASE WHEN $11 THEN $12 ELSE auto_install_until END,
		static_prefix = $13, static_gateway = $14, static_dns = $15
		WHERE id = 1`, s.Enabled, s.AdminUser, s.ComputerPrefix, s.Edition, s.ProductKey, s.TimeZone, by,
		setPassword, ct, nonce, setAuto, autoUntil, s.StaticPrefix, s.StaticGateway, s.StaticDNS)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save settings")
	}
	return h.Overview(c)
}

// ─── Overview / readiness ───────────────────────────────────────────────────

type readinessItem struct {
	Key    string `json:"key"`
	Label  string `json:"label"`
	OK     bool   `json:"ok"`
	Detail string `json:"detail"`
}

func (h *OSDeployHandler) readiness(s osDeploySettings) []readinessItem {
	h.mu.Lock()
	dhcpUp, tftpUp, dErr, tErr := h.dhcpUp, h.tftpUp, h.dhcpErr, h.tftpErr
	h.mu.Unlock()
	var out []readinessItem
	add := func(key, label string, ok bool, detail string) {
		out = append(out, readinessItem{key, label, ok, detail})
	}

	svc := "Running on " + h.cfg.ServerIP + " (UDP 67, 4011, 69)."
	if !h.cfg.Enabled {
		svc = "Set PXE_ENABLED=true in server/.env and restart the API (run it as administrator)."
	} else if !dhcpUp || !tftpUp {
		svc = strings.TrimSpace("Could not open the network-boot ports: " + dErr + " " + tErr)
	}
	add("service", "Network boot service on the server", h.cfg.Enabled && dhcpUp && tftpUp, svc)

	if h.cfg.UEFIMode != "ipxe" {
		missing := []string{}
		for _, f := range []string{"bootmgfw.efi", filepath.Join("Boot", "BCD"), filepath.Join("Boot", "boot.sdi"), filepath.Join("Boot", "boot.wim")} {
			if firstExisting(filepath.Join(h.cfg.TFTPDir, f)) == "" {
				missing = append(missing, f)
			}
		}
		if len(missing) == 0 {
			add("bootfiles", "Secure Boot network-boot files (Microsoft signed)", true, h.cfg.TFTPDir)
		} else {
			add("bootfiles", "Secure Boot network-boot files (Microsoft signed)", false,
				"Missing in "+h.cfg.TFTPDir+": "+strings.Join(missing, ", ")+". Run ops/os-deploy/setup-os-deploy.ps1.")
		}
	} else {
		missingBoot := []string{}
		for _, f := range []string{h.cfg.UEFIBootFile, h.cfg.BIOSBootFile, "wimboot"} {
			if firstExisting(filepath.Join(h.cfg.BootDir, f)) == "" {
				missingBoot = append(missingBoot, f)
			}
		}
		if len(missingBoot) == 0 {
			add("bootfiles", "Boot programs (iPXE, wimboot)", true, h.cfg.BootDir)
		} else {
			add("bootfiles", "Boot programs (iPXE, wimboot)", false,
				"Missing in "+h.cfg.BootDir+": "+strings.Join(missingBoot, ", ")+". Run ops/os-deploy/setup-os-deploy.ps1.")
		}
	}

	missingWin := []string{}
	for _, n := range []string{"BCD", "boot.sdi", "boot.wim"} {
		if h.sourceFile(n) == "" {
			missingWin = append(missingWin, n)
		}
	}
	if firstExisting(filepath.Join(h.cfg.SourceDir, "sources", "setup.exe")) == "" {
		missingWin = append(missingWin, "sources\\setup.exe")
	}
	if firstExisting(filepath.Join(h.cfg.SourceDir, "sources", "install.wim"),
		filepath.Join(h.cfg.SourceDir, "sources", "install.esd"),
		filepath.Join(h.cfg.SourceDir, "sources", "install.swm")) == "" {
		missingWin = append(missingWin, "sources\\install.wim")
	}
	if len(missingWin) == 0 {
		add("windows", "Windows installation files", true, h.cfg.SourceDir)
	} else {
		add("windows", "Windows installation files", false,
			"Missing in "+h.cfg.SourceDir+": "+strings.Join(missingWin, ", ")+". Copy the Windows ISO with ops/os-deploy/setup-os-deploy.ps1.")
	}

	shareOK := h.cfg.SMBShare != "" && h.cfg.SMBUser != "" && h.cfg.SMBPassword != "" &&
		!strings.ContainsAny(h.cfg.SMBPassword+h.cfg.SMBUser+h.cfg.SMBShare, "\"\r\n")
	shareDetail := h.cfg.SMBShare
	if !shareOK {
		shareDetail = "Set PXE_SMB_SHARE, PXE_SMB_USER and PXE_SMB_PASSWORD (no quote characters) in server/.env."
	}
	add("share", "Windows files shared on the network", shareOK, shareDetail)

	httpOK := strings.HasPrefix(h.cfg.HTTPBase, "http://")
	add("http", "Download address for the PCs", httpOK, map[bool]string{
		true:  h.cfg.HTTPBase,
		false: "Set PXE_SERVER_IP (or PXE_HTTP_BASE=http://<server ip>:<port>) — iPXE needs plain http.",
	}[httpOK])

	add("password", "Admin account password", s.HasPassword, map[bool]string{
		true: "Account " + s.AdminUser + " will be created on every installed PC.", false: "Set it in Settings.",
	}[s.HasPassword])

	p, name := h.latestTrackerInstaller()
	add("tracker", "Alpha tracker installer", p != "", map[bool]string{
		true: name, false: "Put AlphaAITracker-Setup-x.y.z.exe in the server setup folder.",
	}[p != ""])

	if pk := h.driverPackages(); len(pk) > 0 {
		var total int64
		for _, p := range pk {
			total += p.Size
		}
		missing := []string{}
		for _, p := range pk {
			if fi, err := os.Stat(filepath.Join(h.cfg.SourceDir, "alpha-drivers", strings.TrimSuffix(p.Name, ".exe"))); err != nil || !fi.IsDir() {
				missing = append(missing, p.Name)
			}
		}
		if len(missing) == 0 {
			add("drivers", "Driver packages", true, strconv.Itoa(len(pk))+" package(s), "+strconv.FormatInt(total>>20, 10)+
				" MB, added to Windows during setup (before its first start).")
		} else {
			add("drivers", "Driver packages", false, "Not unpacked yet: "+strings.Join(missing, ", ")+
				". Run innoextract into "+filepath.Join(h.cfg.SourceDir, "alpha-drivers")+".")
		}
	} else {
		add("drivers", "Driver packages", true, "None (optional). Put the vendor's driver .exe files in "+h.cfg.DriversDir+".")
	}

	add("enabled", "Network boot switched on", s.Enabled, map[bool]string{
		true: "New PCs that start from the network will appear below.", false: "Switch it on at the top of this page.",
	}[s.Enabled])
	return out
}

// viewStatusSQL groups PCs the way the page shows them (tabs and counts): a PC whose tracker is
// installed counts as installed even when "Install again" left it approved; a PC from an imported
// list that never network-booted is "planned".
const viewStatusSQL = `CASE
	WHEN status = 'ignored' THEN 'ignored'
	WHEN status = 'failed' THEN 'failed'
	WHEN status = 'installed' OR stage = 'tracker' THEN 'installed'
	WHEN status IN ('approved', 'installing', 'windows_ready') THEN 'installing'
	WHEN NOT boot_seen THEN 'planned'
	ELSE 'waiting' END`

// Overview handles GET /api/v1/os-deploy/overview.
func (h *OSDeployHandler) Overview(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	s, err := h.loadSettings(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load settings")
	}
	counts := map[string]int{}
	rows, err := h.pool.Query(ctx, `SELECT `+viewStatusSQL+`, COUNT(*) FROM os_deploy_pcs GROUP BY 1`)
	if err == nil {
		for rows.Next() {
			var st string
			var n int
			if rows.Scan(&st, &n) == nil {
				counts[st] = n
			}
		}
		rows.Close()
	}
	var withStatic int
	_ = h.pool.QueryRow(ctx, `SELECT COUNT(*) FROM os_deploy_pcs WHERE static_ip <> ''`).Scan(&withStatic)
	counts["withStaticIp"] = withStatic
	return c.JSON(http.StatusOK, map[string]any{
		"settings":  s,
		"readiness": h.readiness(s),
		"counts":    counts,
		"serverIp":  h.cfg.ServerIP,
	})
}

// ─── PCs ────────────────────────────────────────────────────────────────────

type osDeployPC struct {
	ID               int64      `json:"id"`
	MAC              string     `json:"mac"`
	Platform         string     `json:"platform"`
	Manufacturer     string     `json:"manufacturer"`
	Product          string     `json:"product"`
	Serial           string     `json:"serial"`
	IP               string     `json:"ip"`
	Hostname         string     `json:"hostname"`
	ComputerName     string     `json:"computerName"`
	Status           string     `json:"status"`
	Stage            string     `json:"stage"`
	LastError        string     `json:"lastError"`
	DiskState        string     `json:"diskState"`
	DiskBytes        int64      `json:"diskBytes"`
	AutoApproved     bool       `json:"autoApproved"`
	FirstSeenAt      time.Time  `json:"firstSeenAt"`
	LastSeenAt       time.Time  `json:"lastSeenAt"`
	ApprovedAt       *time.Time `json:"approvedAt"`
	InstallStartedAt *time.Time `json:"installStartedAt"`
	InstalledAt      *time.Time `json:"installedAt"`
	// Live view (computed on every request; the page refreshes every 5 s).
	Activity          string     `json:"activity"`     // what the PC is doing right now, in plain words
	ActivityTone      string     `json:"activityTone"` // active | ok | warn | idle
	Percent           *int       `json:"percent"`      // boot-image download progress, when downloading
	TrackerVersion    string     `json:"trackerVersion"`
	TrackerLastSeenAt *time.Time `json:"trackerLastSeenAt"`
	TrackerOnline     bool       `json:"trackerOnline"`
	StaticIP          string     `json:"staticIp"`
	BootSeen          bool       `json:"bootSeen"` // false = added from an imported list, not connected yet
	// Driver packages installed on the first start (0 total = none reported yet).
	DriversTotal     int        `json:"driversTotal"`
	DriversDone      int        `json:"driversDone"`
	DriversCurrent   string     `json:"driversCurrent"` // display name of the package installing now
	DriversFailed    []string   `json:"driversFailed"`  // "Intel graphics (exit 1)"
	DriversUpdatedAt *time.Time `json:"driversUpdatedAt"`
	driversFailedRaw string
	KeyID            int64  `json:"keyId"`     // 0 = none assigned yet (the pool gives one at install)
	KeyMasked        string `json:"keyMasked"` // *****-*****-*****-*****-ABCDE
	KeyUsed          bool   `json:"keyUsed"`   // Windows Setup received it
}

// liveActivity fills the live fields of p (raw MAC in mac).
func (h *OSDeployHandler) liveActivity(ctx context.Context, p *osDeployPC, mac string) {
	now := time.Now()
	var ver, liveIPs string
	var seen time.Time
	tracked := h.pool.QueryRow(ctx, `SELECT COALESCE(client_version, ''), last_seen_at, COALESCE(ip_addresses, '') FROM machines
		WHERE regexp_replace(lower(mac_address), '[^0-9a-f]', '', 'g') LIKE '%' || $1 || '%'
		ORDER BY last_seen_at DESC NULLS LAST LIMIT 1`, mac).Scan(&ver, &seen, &liveIPs) == nil
	if tracked {
		p.TrackerVersion = strings.TrimSuffix(ver, ".0")
		p.TrackerLastSeenAt = &seen
		p.TrackerOnline = now.Sub(seen) < 3*time.Minute && now.Sub(seen) > -time.Minute
		// Show the PC's CURRENT address (from the live machines row), not the one captured at
		// install time, so the installed view never shows a stale IP.
		if live := lowestLANIPv4(liveIPs); live != "" {
			p.IP = live
		}
	}
	// Drivers installing right now (first start, after the tracker): show that before anything else.
	if p.DriversTotal > 0 && p.DriversDone < p.DriversTotal && p.DriversUpdatedAt != nil {
		pct := p.DriversDone * 100 / p.DriversTotal
		p.Percent = &pct
		if now.Sub(*p.DriversUpdatedAt) < 45*time.Minute {
			p.Activity = fmt.Sprintf("Installing drivers %d of %d", p.DriversDone+1, p.DriversTotal)
			if p.DriversCurrent != "" {
				p.Activity += ": " + p.DriversCurrent
			}
			p.ActivityTone = "active"
		} else {
			p.Activity, p.ActivityTone = fmt.Sprintf("Driver install stopped at %d of %d: check the PC", p.DriversDone, p.DriversTotal), "warn"
		}
		return
	}
	if tracked {
		if p.TrackerOnline {
			p.Activity, p.ActivityTone = "Windows running, tracker v"+p.TrackerVersion+" online", "ok"
		} else {
			p.Activity, p.ActivityTone = "Tracker v"+p.TrackerVersion+" offline (PC off or disconnected)", "idle"
		}
		return
	}
	var bp *bootProgress
	if p.IP != "" {
		h.mu.Lock()
		if b := h.boot[p.IP]; b != nil && now.Sub(b.At) < 30*time.Minute {
			c := *b
			bp = &c
		}
		h.mu.Unlock()
	}
	quiet := now.Sub(p.LastSeenAt)
	early := p.Stage == "dhcp" || p.Stage == "tftp" || p.Stage == "ipxe"
	switch {
	case !p.BootSeen && (p.Status == "waiting" || p.Status == "approved"):
		p.Activity, p.ActivityTone = "Planned (from your list): not connected yet. Start it with F12 → network boot", "idle"
	case p.Status == "ignored":
		p.Activity, p.ActivityTone = "Ignored: starts from its own disk", "idle"
	case p.Status == "failed":
		p.Activity, p.ActivityTone = "Install failed: see the message under Status", "warn"
	case p.Status == "installed":
		p.Activity, p.ActivityTone = "Installed; the tracker has not reported yet", "idle"
	case p.Status == "windows_ready":
		p.Activity, p.ActivityTone = "Windows started, installing the tracker…", "active"
	case p.Status == "installing" && !early:
		mins := 0
		if p.InstallStartedAt != nil {
			mins = int(now.Sub(*p.InstallStartedAt).Minutes())
		}
		if mins <= 45 {
			p.Activity, p.ActivityTone = fmt.Sprintf("Windows Setup is installing Windows (%d min so far, usually 10–25)", mins), "active"
		} else {
			p.Activity, p.ActivityTone = fmt.Sprintf("Windows Setup is taking longer than usual (%d min): check the PC's screen", mins), "warn"
		}
	case bp != nil && bp.State == "running" && now.Sub(bp.At) < 15*time.Second:
		pct := int(bp.Sent * 100 / bp.Total)
		p.Percent = &pct
		p.Activity, p.ActivityTone = fmt.Sprintf("Downloading Windows Setup boot image: %d%% (%d of %d MB)", pct, bp.Sent>>20, bp.Total>>20), "active"
	case bp != nil && bp.State == "running":
		pct := int(bp.Sent * 100 / bp.Total)
		p.Percent = &pct
		p.Activity, p.ActivityTone = fmt.Sprintf("Boot image download paused at %d%%: waiting for the PC…", pct), "warn"
	case bp != nil && bp.State == "stopped" && early:
		p.Activity, p.ActivityTone = fmt.Sprintf("Boot download stopped at %d%%: restart the PC and choose network boot (F12)", bp.Sent*100/bp.Total), "warn"
	case bp != nil && bp.State == "done" && early:
		p.Activity, p.ActivityTone = "Boot image downloaded, starting Windows Setup…", "active"
	case p.Status == "waiting":
		p.Activity, p.ActivityTone = "Waiting for approval (click Install)", "idle"
	case early && quiet > 2*time.Minute:
		p.Activity, p.ActivityTone = "No signal from the PC: restart it and choose network boot (F12)", "warn"
	case early:
		p.Activity, p.ActivityTone = "PC is network-booting…", "active"
	default:
		p.Activity, p.ActivityTone = "Waiting for the PC", "idle"
	}
}

// ListPCs handles GET /api/v1/os-deploy/pcs?search=&status=&page=&perPage=.
func (h *OSDeployHandler) ListPCs(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	page, _ := strconv.Atoi(c.QueryParam("page"))
	per, _ := strconv.Atoi(c.QueryParam("perPage"))
	if page < 1 {
		page = 1
	}
	if per < 1 || per > 200 {
		per = 50
	}
	search := strings.ToLower(strings.TrimSpace(c.QueryParam("search")))
	status := c.QueryParam("status")
	where := []string{"TRUE"}
	args := []any{}
	if search != "" {
		args = append(args, "%"+search+"%", "%"+macHexRe.ReplaceAllString(search, "")+"%")
		where = append(where, fmt.Sprintf(`(lower(hostname || ' ' || manufacturer || ' ' || product || ' ' || serial || ' ' || ip || ' ' || static_ip) LIKE $%d
			OR ($%d <> '%%%%' AND mac LIKE $%d))`, len(args)-1, len(args), len(args)))
	}
	switch status {
	case "":
	case "new": // every PC that is not installed yet (the "New PCs" tab)
		where = append(where, "("+viewStatusSQL+") <> 'installed'")
	default:
		args = append(args, status)
		where = append(where, fmt.Sprintf("(%s) = $%d", viewStatusSQL, len(args)))
	}
	w := strings.Join(where, " AND ")
	var total int
	if err := h.pool.QueryRow(ctx, "SELECT COUNT(*) FROM os_deploy_pcs WHERE "+w, args...).Scan(&total); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load PCs")
	}
	s, _ := h.loadSettings(ctx)
	args = append(args, per, (page-1)*per)
	rows, err := h.pool.Query(ctx, fmt.Sprintf(`SELECT id, mac, platform, manufacturer, product, serial, ip, hostname,
		status, stage, last_error, first_seen_at, last_seen_at, approved_at, install_started_at, installed_at,
		disk_state, disk_bytes, auto_approved, static_ip, boot_seen,
		drivers_total, drivers_done, drivers_current, drivers_failed, drivers_updated_at
		FROM os_deploy_pcs WHERE %s
		ORDER BY CASE status WHEN 'waiting' THEN 0 WHEN 'approved' THEN 1 WHEN 'installing' THEN 2
		         WHEN 'windows_ready' THEN 3 WHEN 'failed' THEN 4 WHEN 'installed' THEN 5 ELSE 6 END,
		         last_seen_at DESC, id
		LIMIT $%d OFFSET $%d`, w, len(args)-1, len(args)), args...)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load PCs")
	}
	defer rows.Close()
	list := []osDeployPC{}
	for rows.Next() {
		var p osDeployPC
		if err := rows.Scan(&p.ID, &p.MAC, &p.Platform, &p.Manufacturer, &p.Product, &p.Serial, &p.IP, &p.Hostname,
			&p.Status, &p.Stage, &p.LastError, &p.FirstSeenAt, &p.LastSeenAt, &p.ApprovedAt, &p.InstallStartedAt,
			&p.InstalledAt, &p.DiskState, &p.DiskBytes, &p.AutoApproved, &p.StaticIP, &p.BootSeen,
			&p.DriversTotal, &p.DriversDone, &p.DriversCurrent, &p.driversFailedRaw, &p.DriversUpdatedAt); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to load PCs")
		}
		p.ComputerName = computerName(s.ComputerPrefix, p.Hostname, p.MAC)
		list = append(list, p)
	}
	rows.Close()
	for i := range list {
		p := &list[i]
		p.DriversFailed = []string{}
		for _, f := range strings.Split(p.driversFailedRaw, ",") {
			if name, code, ok := strings.Cut(f, ":"); ok {
				p.DriversFailed = append(p.DriversFailed, h.driverLabel(name)+" (exit "+code+")")
			}
		}
		if p.DriversCurrent != "" {
			p.DriversCurrent = h.driverLabel(p.DriversCurrent)
		}
		h.liveActivity(ctx, &list[i], list[i].MAC)
		list[i].KeyID, list[i].KeyMasked, list[i].KeyUsed = h.pcKeyInfo(ctx, list[i].ID)
		list[i].MAC = prettyMAC(list[i].MAC)
	}
	totalPages := (total + per - 1) / per
	return c.JSON(http.StatusOK, map[string]any{"data": list, "page": page, "perPage": per, "total": total, "totalPages": totalPages})
}

type idsBody struct {
	IDs []int64 `json:"ids"`
	All bool    `json:"allWaiting"`
}

func (h *OSDeployHandler) bindIDs(c echo.Context) (idsBody, error) {
	var b idsBody
	if err := c.Bind(&b); err != nil {
		return b, apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if !b.All && (len(b.IDs) == 0 || len(b.IDs) > 1000) {
		return b, apiErr(c, http.StatusBadRequest, "Select at least one PC")
	}
	return b, nil
}

// Install handles POST /api/v1/os-deploy/pcs/install {ids | allWaiting}.
// Each PC gets a fresh token; PCs waiting at the iPXE screen start within ~15 s.
func (h *OSDeployHandler) Install(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	b, err := h.bindIDs(c)
	if err != nil {
		return err
	}
	ctx := c.Request().Context()
	s, err := h.loadSettings(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load settings")
	}
	for _, r := range h.readiness(s) {
		if !r.OK && r.Key != "enabled" {
			return apiErr(c, http.StatusConflict, "Not ready: "+r.Label+" — "+r.Detail)
		}
	}
	if !s.Enabled {
		return apiErr(c, http.StatusConflict, "Switch network boot on first")
	}
	userID, _ := c.Get("user_id").(string)
	var by *string
	if userID != "" {
		by = &userID
	}
	var ids []int64
	if b.All {
		rows, err := h.pool.Query(ctx, `SELECT id FROM os_deploy_pcs WHERE status = 'waiting'`)
		if err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to load PCs")
		}
		for rows.Next() {
			var id int64
			if rows.Scan(&id) == nil {
				ids = append(ids, id)
			}
		}
		rows.Close()
	} else {
		ids = b.IDs
	}
	n := 0
	for _, id := range ids {
		tag, err := h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET status = 'approved', token = $2, approved_at = NOW(),
			approved_by = $3::uuid, install_started_at = NULL, installed_at = NULL, last_error = '', auto_approved = FALSE,
			updated_at = NOW()
			WHERE id = $1`, id, newDeployToken(), by)
		if err == nil {
			n += int(tag.RowsAffected())
		}
	}
	log.Printf("[os-deploy] %d PC(s) approved for Windows install by %s", n, userID)
	return c.JSON(http.StatusOK, map[string]int{"approved": n})
}

// Ignore handles POST /api/v1/os-deploy/pcs/ignore {ids}: the PC is never answered again.
// Unignore handles POST /api/v1/os-deploy/pcs/unignore {ids} or {allWaiting: true} = every ignored PC.
// The PC goes back to "waiting": nothing is installed until an admin clicks Install.
func (h *OSDeployHandler) Unignore(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	b, err := h.bindIDs(c)
	if err != nil {
		return err
	}
	tag, err := h.pool.Exec(c.Request().Context(), `UPDATE os_deploy_pcs SET status = 'waiting', last_error = '', updated_at = NOW()
		WHERE status = 'ignored' AND ($2 OR id = ANY($1))`, b.IDs, b.All)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to update PCs")
	}
	return c.JSON(http.StatusOK, map[string]int64{"updated": tag.RowsAffected()})
}

func (h *OSDeployHandler) Ignore(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	b, err := h.bindIDs(c)
	if err != nil {
		return err
	}
	tag, err := h.pool.Exec(c.Request().Context(), `UPDATE os_deploy_pcs SET status = 'ignored', token = '', updated_at = NOW()
		WHERE id = ANY($1)`, b.IDs)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to update PCs")
	}
	return c.JSON(http.StatusOK, map[string]int64{"updated": tag.RowsAffected()})
}

// Wake handles POST /api/v1/os-deploy/pcs/wake {ids}: Wake-on-LAN magic packets.
func (h *OSDeployHandler) Wake(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	b, err := h.bindIDs(c)
	if err != nil {
		return err
	}
	rows, err := h.pool.Query(c.Request().Context(), `SELECT mac FROM os_deploy_pcs WHERE id = ANY($1)`, b.IDs)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load PCs")
	}
	defer rows.Close()
	sent := 0
	for rows.Next() {
		var m string
		if rows.Scan(&m) != nil {
			continue
		}
		raw, err := hex.DecodeString(m)
		if err == nil && pxe.WakeOnLAN(h.cfg.ServerIP, raw) == nil {
			sent++
		}
	}
	return c.JSON(http.StatusOK, map[string]int{"sent": sent})
}

// RenameMachine handles PATCH /api/v1/machines/:id/identity {hostname, staticIp, gateway} from the
// PCs page. It renames / re-IPs ANY tracked PC via the apply_identity command the tracker already
// handles — no OS Deployment row needed. A name change reboots the PC after ~45 s.
//
// The static IP keeps the PC on its CURRENT subnet: the gateway defaults to the subnet's .1
// (overridable) and the prefix to /24, so a PC at 10.60.10.207 can be moved to 10.60.10.50 and
// stay reachable. Empty staticIp switches the PC back to DHCP.
func (h *OSDeployHandler) RenameMachine(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	machineUUID := strings.TrimSpace(c.Param("id"))
	var mac string
	if err := h.pool.QueryRow(ctx, `SELECT COALESCE(mac_address,'') FROM machines WHERE id = $1::uuid`, machineUUID).Scan(&mac); err != nil {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	nm := normMAC(mac)
	if nm == "" {
		return apiErr(c, http.StatusBadRequest, "This PC has no MAC address on record, so its name or IP cannot be changed from here.")
	}

	var ipsCSV string
	_ = h.pool.QueryRow(ctx, `SELECT COALESCE(ip_addresses,'') FROM machines WHERE id = $1::uuid`, machineUUID).Scan(&ipsCSV)
	myLiveIP := lowestLANIPv4(ipsCSV)

	var req struct {
		Hostname *string `json:"hostname"`
		StaticIP *string `json:"staticIp"` // "" = back to DHCP
		Gateway  *string `json:"gateway"`  // optional; empty = subnet .1
		Swap     bool    `json:"swap"`     // on an IP clash, exchange IPs with the PC that has it
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}

	sec := applyIdentitySecret{MAC: prettyMAC(nm), DNS: []string{}, Prefix: 24}
	changed := false

	if req.Hostname != nil {
		hn := strings.ToUpper(strings.TrimSpace(*req.Hostname))
		if msg := computerNameError(hn); msg != "" {
			return apiErr(c, http.StatusBadRequest, msg)
		}
		sec.Hostname = hn
		if hn != "" {
			changed = true
		}
	}

	// A swap partner, filled when the entered IP is already another PC's static IP.
	var swapMAC, swapUUID, swapName string

	if req.StaticIP != nil {
		v := strings.TrimSpace(*req.StaticIP)
		if v == "" {
			sec.ReleaseStatic = true // switch the NIC back to DHCP
			changed = true
		} else {
			ip := net.ParseIP(v).To4()
			if ip == nil {
				return apiErr(c, http.StatusBadRequest, "Static IP must be an IPv4 address like 10.60.10.50")
			}
			v = ip.String()
			gw := deriveGateway(ip)
			if req.Gateway != nil && strings.TrimSpace(*req.Gateway) != "" {
				g := net.ParseIP(strings.TrimSpace(*req.Gateway)).To4()
				if g == nil {
					return apiErr(c, http.StatusBadRequest, "Gateway must be an IPv4 address")
				}
				gw = g.String()
			}
			if v == gw {
				return apiErr(c, http.StatusBadRequest, "The IP cannot be the gateway address")
			}
			if srv := net.ParseIP(h.cfg.ServerIP).To4(); srv != nil && ip.Equal(srv) {
				return apiErr(c, http.StatusBadRequest, "That is the Alpha server's own IP")
			}
			// Is this IP already used by ANY other system — a saved static IP, or a live/current
			// address another PC reports? Two systems must never share one IP.
			otherUUID, otherMac, otherHost := h.ipHolder(ctx, v, machineUUID, nm)
			if otherUUID != "" || otherMac != "" {
				if !req.Swap {
					other := otherHost
					if other == "" {
						other = prettyMAC(otherMac)
					}
					// 409 → the web offers "Swap IPs".
					return c.JSON(http.StatusConflict, map[string]any{
						"code": "ip_taken", "message": v + " is already assigned to " + other + ".",
						"canSwap": true, "otherPc": other, "myIp": myLiveIP,
					})
				}
				swapMAC = otherMac
				swapUUID = otherUUID
				swapName = otherHost
				if swapName == "" {
					swapName = prettyMAC(otherMac)
				}
				if swapUUID == "" && swapMAC != "" {
					swapUUID = h.machineIDByMAC(ctx, swapMAC)
				}
			}
			sec.StaticIP = v
			sec.Gateway = gw
			changed = true
		}
	}

	if !changed {
		return c.JSON(http.StatusOK, map[string]any{"ok": true})
	}

	out := map[string]any{"ok": true, "applied": "queued"}

	// Swap: give the other PC THIS PC's current IP (or DHCP if we don't know it), so neither is lost.
	if swapMAC != "" {
		otherSec := applyIdentitySecret{MAC: prettyMAC(swapMAC), DNS: []string{}, Prefix: 24}
		if myLiveIP != "" {
			if sip := net.ParseIP(myLiveIP).To4(); sip != nil {
				otherSec.StaticIP = myLiveIP
				otherSec.Gateway = deriveGateway(sip)
			}
		}
		if otherSec.StaticIP == "" {
			otherSec.ReleaseStatic = true
		}
		_, _ = h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET static_ip = $2, updated_at = NOW() WHERE mac = $1`, swapMAC, otherSec.StaticIP)
		if swapUUID != "" {
			if err := h.queueIdentityCommand(ctx, swapUUID, otherSec); err != nil {
				log.Printf("[machines] swap queue for %s: %v", prettyMAC(swapMAC), err)
			}
		}
		out["swappedWith"] = swapName
	}

	// Keep OS Deployment in sync when this PC also has a row there (so both pages agree).
	_, _ = h.pool.Exec(ctx, `UPDATE os_deploy_pcs
		SET hostname = CASE WHEN $2 <> '' THEN $2 ELSE hostname END, static_ip = $3, updated_at = NOW()
		WHERE mac = $1`, nm, sec.Hostname, sec.StaticIP)

	if err := h.queueIdentityCommand(ctx, machineUUID, sec); err != nil {
		log.Printf("[machines] queue apply_identity %s: %v", prettyMAC(nm), err)
		return apiErr(c, http.StatusInternalServerError, "Could not queue the change to the PC")
	}
	return c.JSON(http.StatusOK, out)
}

// SwapIP handles POST /api/v1/machines/:id/swap-ip {otherId}. It exchanges the two PCs' current
// IPs — each becomes a fixed IP equal to the other's address — so no IP is lost and none is shared.
func (h *OSDeployHandler) SwapIP(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	aUUID := strings.TrimSpace(c.Param("id"))
	var body struct {
		OtherID string `json:"otherId"`
	}
	if err := c.Bind(&body); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	bUUID := strings.TrimSpace(body.OtherID)
	if bUUID == "" || bUUID == aUUID {
		return apiErr(c, http.StatusBadRequest, "Pick a different PC to swap with")
	}

	read := func(id string) (mac, ip string, ok bool) {
		var macRaw, ipsCSV string
		if err := h.pool.QueryRow(ctx, `SELECT COALESCE(mac_address,''), COALESCE(ip_addresses,'') FROM machines WHERE id = $1::uuid`, id).Scan(&macRaw, &ipsCSV); err != nil {
			return "", "", false
		}
		return normMAC(macRaw), lowestLANIPv4(ipsCSV), true
	}
	aMac, aIP, aOK := read(aUUID)
	bMac, bIP, bOK := read(bUUID)
	if !aOK || !bOK {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	if aMac == "" || bMac == "" {
		return apiErr(c, http.StatusBadRequest, "Both PCs need a MAC address on record to swap.")
	}
	if aIP == "" || bIP == "" {
		return apiErr(c, http.StatusBadRequest, "Both PCs need a current IP address to swap.")
	}

	secA := applyIdentitySecret{MAC: prettyMAC(aMac), DNS: []string{}, Prefix: 24, StaticIP: bIP, Gateway: deriveGateway(net.ParseIP(bIP))}
	secB := applyIdentitySecret{MAC: prettyMAC(bMac), DNS: []string{}, Prefix: 24, StaticIP: aIP, Gateway: deriveGateway(net.ParseIP(aIP))}

	_, _ = h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET static_ip = $2, updated_at = NOW() WHERE mac = $1`, aMac, bIP)
	_, _ = h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET static_ip = $2, updated_at = NOW() WHERE mac = $1`, bMac, aIP)

	if err := h.queueIdentityCommand(ctx, aUUID, secA); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Could not queue the change to this PC")
	}
	if err := h.queueIdentityCommand(ctx, bUUID, secB); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Queued this PC, but could not reach the other PC")
	}
	return c.JSON(http.StatusOK, map[string]any{"ok": true, "applied": "queued", "thisIp": bIP, "otherIp": aIP})
}

// ipHolder reports which OTHER system already uses IP v — first a saved static assignment, then a
// live/current address another PC reports. Returns (machineUUID, normMAC, hostname); all empty when
// the IP is free. selfUUID / selfMAC identify the PC being changed, so it never clashes with itself.
func (h *OSDeployHandler) ipHolder(ctx context.Context, v, selfUUID, selfMAC string) (uuid, mac, host string) {
	// 1) A deliberate static IP in OS Deployment.
	if h.pool.QueryRow(ctx, `SELECT mac, COALESCE(hostname,'') FROM os_deploy_pcs WHERE static_ip = $1 AND mac <> $2 LIMIT 1`, v, selfMAC).
		Scan(&mac, &host) == nil && mac != "" {
		return h.machineIDByMAC(ctx, mac), mac, host
	}
	// 2) A live/current address another tracked PC reports (reduces DHCP clashes too).
	var macRaw string
	if h.pool.QueryRow(ctx, `SELECT id::text, COALESCE(mac_address,''), hostname FROM machines
		WHERE id <> $1::uuid AND status <> 'disabled'
		  AND (',' || replace(COALESCE(ip_addresses,''), ' ', '') || ',') LIKE '%,' || $2 || ',%'
		ORDER BY last_seen_at DESC NULLS LAST LIMIT 1`, selfUUID, v).
		Scan(&uuid, &macRaw, &host) == nil {
		return uuid, normMAC(macRaw), host
	}
	return "", "", ""
}

// deriveGateway returns the usual gateway for an IPv4's /24 subnet (x.y.z.1).
func deriveGateway(ip net.IP) string {
	v4 := ip.To4()
	if v4 == nil {
		return ""
	}
	return fmt.Sprintf("%d.%d.%d.1", v4[0], v4[1], v4[2])
}

// queueIdentityCommand replaces any pending apply_identity for a PC with a fresh one and wakes it.
func (h *OSDeployHandler) queueIdentityCommand(ctx context.Context, machineUUID string, sec applyIdentitySecret) error {
	body, err := json.Marshal(sec)
	if err != nil {
		return err
	}
	_, _ = h.pool.Exec(ctx, `UPDATE machine_commands SET status='failed', error='replaced by a newer identity', secret='', updated_at=NOW()
		WHERE machine_uuid = $1::uuid AND kind='apply_identity' AND status IN ('pending','sent')`, machineUUID)
	if _, err := h.pool.Exec(ctx, `INSERT INTO machine_commands (machine_uuid, kind, target_user, secret)
		VALUES ($1::uuid, 'apply_identity', '', $2)`, machineUUID, string(body)); err != nil {
		return err
	}
	if h.notifyPC != nil {
		h.notifyPC(machineUUID)
	}
	return nil
}

// UpdatePC handles PATCH /api/v1/os-deploy/pcs/:id {hostname, staticIp, keyId}.
// For an already-installed PC, hostname/staticIp changes also queue apply_identity so the
// tracker applies them on Windows (name change reboots the PC).
func (h *OSDeployHandler) UpdatePC(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	id, err := strconv.ParseInt(c.Param("id"), 10, 64)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid id")
	}
	// Every field is optional: only the ones sent are changed.
	var req struct {
		Hostname *string `json:"hostname"`
		StaticIP *string `json:"staticIp"` // "" = keep DHCP
		KeyID    *int64  `json:"keyId"`    // 0 = no fixed key (the pool gives one at install)
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	ctx := c.Request().Context()
	var exists bool
	if err := h.pool.QueryRow(ctx, `SELECT EXISTS (SELECT 1 FROM os_deploy_pcs WHERE id = $1)`, id).Scan(&exists); err != nil || !exists {
		return apiErr(c, http.StatusNotFound, "PC not found")
	}
	identityChanged := false
	if req.Hostname != nil {
		hn := strings.ToUpper(strings.TrimSpace(*req.Hostname))
		if msg := computerNameError(hn); msg != "" {
			return apiErr(c, http.StatusBadRequest, msg)
		}
		if hn != "" {
			var other string
			if err := h.pool.QueryRow(ctx, `SELECT mac FROM os_deploy_pcs WHERE upper(hostname) = $1 AND id <> $2 LIMIT 1`, hn, id).Scan(&other); err == nil {
				return apiErr(c, http.StatusConflict, "Another PC ("+prettyMAC(other)+") already uses the name "+hn)
			}
		}
		if _, err := h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET hostname = $2, updated_at = NOW() WHERE id = $1`, id, hn); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to save")
		}
		identityChanged = true
	}
	if req.StaticIP != nil {
		s, err := h.loadSettings(ctx)
		if err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to load settings")
		}
		ip, err := h.validStaticIP(ctx, *req.StaticIP, id, s.StaticPrefix, s.StaticGateway)
		if err != nil {
			return apiErr(c, http.StatusBadRequest, err.Error())
		}
		if _, err := h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET static_ip = $2, updated_at = NOW() WHERE id = $1`, id, ip); err != nil {
			return apiErr(c, http.StatusConflict, "That static IP is already set for another PC")
		}
		identityChanged = true
	}
	if req.KeyID != nil {
		if err := h.assignKey(ctx, id, *req.KeyID); err != nil {
			return apiErr(c, http.StatusConflict, err.Error())
		}
	}
	out := map[string]any{"ok": true}
	if identityChanged {
		applied, detail := h.queueApplyIdentity(ctx, id)
		out["applied"] = applied
		if detail != "" {
			out["detail"] = detail
		}
	}
	return c.JSON(http.StatusOK, out)
}

// ReleaseStaticIP handles POST /api/v1/os-deploy/pcs/release-static-ip {ids | all}.
// Clears static_ip in the DB and, for installed PCs with a registered tracker, queues
// apply_identity with releaseStatic so Windows switches back to DHCP.
func (h *OSDeployHandler) ReleaseStaticIP(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	var req struct {
		IDs []int64 `json:"ids"`
		All bool    `json:"all"` // every PC that currently has a static IP
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if !req.All && (len(req.IDs) == 0 || len(req.IDs) > 1000) {
		return apiErr(c, http.StatusBadRequest, "Select at least one PC")
	}
	ctx := c.Request().Context()
	rows, err := h.pool.Query(ctx, `
		SELECT id FROM os_deploy_pcs
		WHERE static_ip <> '' AND ($2 OR id = ANY($1))
		ORDER BY id`, req.IDs, req.All)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load PCs")
	}
	var ids []int64
	for rows.Next() {
		var id int64
		if rows.Scan(&id) == nil {
			ids = append(ids, id)
		}
	}
	rows.Close()
	if len(ids) == 0 {
		return c.JSON(http.StatusOK, map[string]any{"released": 0, "queued": 0, "savedOnly": 0})
	}
	if _, err := h.pool.Exec(ctx, `
		UPDATE os_deploy_pcs SET static_ip = '', updated_at = NOW()
		WHERE id = ANY($1) AND static_ip <> ''`, ids); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to clear static IPs")
	}
	queued, savedOnly := 0, 0
	for _, id := range ids {
		applied, _ := h.queueApplyIdentity(ctx, id)
		if applied == "queued" {
			queued++
		} else {
			savedOnly++
		}
	}
	return c.JSON(http.StatusOK, map[string]any{
		"released":  len(ids),
		"queued":    queued,
		"savedOnly": savedOnly,
	})
}

// applyIdentitySecret is the JSON payload in machine_commands.secret for kind apply_identity.
type applyIdentitySecret struct {
	Hostname      string   `json:"hostname"`
	StaticIP      string   `json:"staticIp"`
	Prefix        int      `json:"prefix"`
	Gateway       string   `json:"gateway"`
	DNS           []string `json:"dns"`
	MAC           string   `json:"mac"`           // pretty MAC for Get-NetAdapter match
	ReleaseStatic bool     `json:"releaseStatic"` // empty staticIp → enable DHCP on the PC
}

// queueApplyIdentity pushes hostname/static IP to an installed PC via the DLP service.
// Returns applied = "queued" | "saved_only" and an optional detail for the web toast.
func (h *OSDeployHandler) queueApplyIdentity(ctx context.Context, pcID int64) (string, string) {
	var mac, hostname, staticIP, status string
	if err := h.pool.QueryRow(ctx, `SELECT mac, hostname, static_ip, status FROM os_deploy_pcs WHERE id = $1`, pcID).
		Scan(&mac, &hostname, &staticIP, &status); err != nil {
		return "saved_only", "Saved, but could not read the PC row"
	}
	if status != "installed" && status != "windows_ready" {
		return "saved_only", "Saved for the next Windows install"
	}
	mid := h.machineIDByMAC(ctx, mac)
	if mid == "" {
		return "saved_only", "Saved — this PC's tracker is not registered yet, so Windows was not updated"
	}
	s, err := h.loadSettings(ctx)
	if err != nil {
		return "saved_only", "Saved, but settings could not be loaded for the push"
	}
	var dns []string
	if s.StaticDNS != "" {
		for _, p := range strings.Split(s.StaticDNS, ",") {
			p = strings.TrimSpace(p)
			if p != "" {
				dns = append(dns, p)
			}
		}
	}
	if dns == nil {
		dns = []string{}
	}
	prefix := s.StaticPrefix
	if prefix <= 0 {
		prefix = 24
	}
	body, err := json.Marshal(applyIdentitySecret{
		Hostname: hostname, StaticIP: staticIP, Prefix: prefix,
		Gateway: s.StaticGateway, DNS: dns, MAC: prettyMAC(mac),
		ReleaseStatic: staticIP == "",
	})
	if err != nil {
		return "saved_only", "Saved, but the push payload failed"
	}
	_, _ = h.pool.Exec(ctx, `
		UPDATE machine_commands SET status='failed', error='replaced by a newer identity', secret='', updated_at=NOW()
		WHERE machine_uuid=$1 AND kind='apply_identity' AND status IN ('pending','sent')`, mid)
	if _, err := h.pool.Exec(ctx, `
		INSERT INTO machine_commands (machine_uuid, kind, target_user, secret)
		VALUES ($1, 'apply_identity', '', $2)`, mid, string(body)); err != nil {
		log.Printf("[os-deploy] queue apply_identity %s: %v", prettyMAC(mac), err)
		return "saved_only", "Saved, but could not queue the push to the PC"
	}
	if h.notifyPC != nil {
		h.notifyPC(mid)
	}
	return "queued", ""
}

func (h *OSDeployHandler) machineIDByMAC(ctx context.Context, mac string) string {
	mac = normMAC(mac)
	if mac == "" {
		return ""
	}
	var id string
	err := h.pool.QueryRow(ctx, `SELECT id::text FROM machines
		WHERE regexp_replace(lower(coalesce(mac_address,'')), '[^0-9a-f]', '', 'g') LIKE '%' || $1 || '%'
		ORDER BY last_seen_at DESC NULLS LAST LIMIT 1`, mac).Scan(&id)
	if err != nil {
		return ""
	}
	return id
}

// DeletePC handles DELETE /api/v1/os-deploy/pcs/:id (it reappears as "waiting" if it boots again).
func (h *OSDeployHandler) DeletePC(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	id, err := strconv.ParseInt(c.Param("id"), 10, 64)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid id")
	}
	if _, err := h.pool.Exec(c.Request().Context(), `DELETE FROM os_deploy_pcs WHERE id = $1`, id); err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to remove PC")
	}
	return c.NoContent(http.StatusNoContent)
}

// readyToInstall: every readiness item that matters for installing is green.
func (h *OSDeployHandler) readyToInstall(s osDeploySettings) bool {
	for _, r := range h.readiness(s) {
		if !r.OK && r.Key != "enabled" {
			return false
		}
	}
	return s.Enabled
}

// PE handles GET /api/v1/pxe/pe?mac=&disk=&size=&mf=&product= — asked every ~10 s by alpha-pe.exe
// inside Windows Setup on a PC that booted with the signed boot manager.
func (h *OSDeployHandler) PE(c echo.Context) error {
	ctx := c.Request().Context()
	mac := normMAC(c.QueryParam("mac"))
	if mac == "" {
		return c.JSON(http.StatusBadRequest, map[string]string{"action": "wait", "message": "bad MAC"})
	}
	exit := func(msg string) error {
		return c.JSON(http.StatusOK, map[string]string{"action": "exit", "message": msg})
	}
	if !h.networkBootOn(ctx) {
		return exit("Network boot is switched off on the Alpha server.")
	}
	if h.protectedMAC(ctx, mac) {
		return exit("This PC is already managed by the Alpha tracker.")
	}
	disk := c.QueryParam("disk")
	if disk != "empty" && disk != "data" && disk != "none" {
		disk = ""
	}
	size, _ := strconv.ParseInt(c.QueryParam("size"), 10, 64)
	clip := func(v string) string {
		v = strings.TrimSpace(v)
		if len(v) > 100 {
			v = v[:100]
		}
		return v
	}
	ip, _, _ := net.SplitHostPort(c.Request().RemoteAddr)
	var id int64
	var status, token string
	err := h.pool.QueryRow(ctx, `INSERT INTO os_deploy_pcs (mac, platform, manufacturer, product, ip, stage, disk_state, disk_bytes)
		VALUES ($1, 'efi', $2, $3, $4, 'ipxe', $5, $6)
		ON CONFLICT (mac) DO UPDATE SET
		    manufacturer = CASE WHEN EXCLUDED.manufacturer <> '' THEN EXCLUDED.manufacturer ELSE os_deploy_pcs.manufacturer END,
		    product = CASE WHEN EXCLUDED.product <> '' THEN EXCLUDED.product ELSE os_deploy_pcs.product END,
		    ip = CASE WHEN EXCLUDED.ip <> '' THEN EXCLUDED.ip ELSE os_deploy_pcs.ip END,
		    disk_state = CASE WHEN EXCLUDED.disk_state <> '' THEN EXCLUDED.disk_state ELSE os_deploy_pcs.disk_state END,
		    disk_bytes = CASE WHEN EXCLUDED.disk_bytes > 0 THEN EXCLUDED.disk_bytes ELSE os_deploy_pcs.disk_bytes END,
		    platform = CASE WHEN os_deploy_pcs.platform = '' THEN 'efi' ELSE os_deploy_pcs.platform END,
		    stage = CASE WHEN os_deploy_pcs.stage IN ('dhcp', 'tftp') THEN 'ipxe' ELSE os_deploy_pcs.stage END,
		    last_seen_at = NOW(), updated_at = NOW()
		RETURNING id, status, token`,
		mac, clip(c.QueryParam("mf")), clip(c.QueryParam("product")), ip, disk, size).Scan(&id, &status, &token)
	if err != nil {
		log.Printf("[os-deploy] pe %s: %v", mac, err)
		return c.JSON(http.StatusOK, map[string]string{"action": "wait", "message": "Alpha server error, retrying..."})
	}

	s, err := h.loadSettings(ctx)
	if err == nil && status == "waiting" && disk == "empty" && s.autoActive() && h.readyToInstall(s) {
		token = newDeployToken()
		tag, err := h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET status = 'approved', token = $2, approved_at = NOW(),
			approved_by = NULL, auto_approved = TRUE, install_started_at = NULL, installed_at = NULL,
			last_error = '', updated_at = NOW() WHERE id = $1 AND status = 'waiting'`, id, token)
		if err == nil && tag.RowsAffected() == 1 {
			status = "approved"
			log.Printf("[os-deploy] %s auto-approved (empty disk, auto-install on)", prettyMAC(mac))
		}
	}

	switch status {
	case "approved":
		if deployTokenRe.MatchString(token) {
			return c.JSON(http.StatusOK, map[string]string{"action": "install", "token": token})
		}
		return exit("")
	case "waiting":
		if disk == "data" {
			return exit("Disk 0 already has data, so it is not erased automatically. To reinstall this PC, " +
				"click Install on the Alpha web page (Device Specs - OS Deployment), then restart it.")
		}
		if disk == "none" {
			return c.JSON(http.StatusOK, map[string]string{"action": "wait",
				"message": "No disk found. The disk may need a storage driver, or check the cables / BIOS SATA mode."})
		}
		msg := "Waiting for approval: on the Alpha web page open Device Specs - OS Deployment and click Install."
		if s.autoActive() && !h.readyToInstall(s) {
			msg = "Auto-install is on but the Alpha server is not ready (see Server readiness on the web page)."
		}
		return c.JSON(http.StatusOK, map[string]string{"action": "wait", "message": msg})
	default:
		return exit("")
	}
}
