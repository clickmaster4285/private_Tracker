package handlers

// OS Deployment: product-key pool and per-PC static IP (migration 116).
//
//	GET    /api/v1/os-deploy/keys          list (keys masked), counts
//	POST   /api/v1/os-deploy/keys/import   {text, label}: every XXXXX-XXXXX-XXXXX-XXXXX-XXXXX in the text
//	DELETE /api/v1/os-deploy/keys/:id      only a key that was never given to Windows Setup
//
// A PC gets its key when Windows Setup downloads its answer file: the key assigned to it by hand,
// otherwise the next free key from the pool (then the Settings key, then Microsoft's generic key).

import (
	"context"
	"errors"
	"fmt"
	"net"
	"net/http"
	"regexp"
	"strconv"
	"strings"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgconn"
	"github.com/labstack/echo/v4"
)

var productKeyRe = regexp.MustCompile(`[A-Za-z0-9]{5}(?:-[A-Za-z0-9]{5}){4}`)

// maskKey shows only the last group: *****-*****-*****-*****-ABCDE.
func maskKey(k string) string {
	if len(k) != 29 {
		return "*****"
	}
	return "*****-*****-*****-*****-" + k[24:]
}

// parseKeys returns the distinct product keys found in free text (one per line, CSV, pasted table…).
func parseKeys(text string) []string {
	seen := map[string]bool{}
	out := []string{}
	for _, m := range productKeyRe.FindAllString(text, -1) {
		k := strings.ToUpper(m)
		if !seen[k] {
			seen[k] = true
			out = append(out, k)
		}
	}
	return out
}

// staticNet is the network a PC switches to at the end of setup.
type staticNet struct {
	MAC     string // AA-BB-CC-DD-EE-FF (Windows Get-NetAdapter format)
	IP      string
	Prefix  int
	Gateway string
	DNS     []string
}

// validStaticIP checks an admin-entered static IP. "" is allowed (keep DHCP).
func (h *OSDeployHandler) validStaticIP(ctx context.Context, ipText string, pcID int64, prefix int, gateway string) (string, error) {
	v := strings.TrimSpace(ipText)
	if v == "" {
		return "", nil
	}
	ip := net.ParseIP(v).To4()
	if ip == nil {
		return "", errors.New("Static IP must be an IPv4 address like 192.168.50.21")
	}
	v = ip.String()
	if srv := net.ParseIP(h.cfg.ServerIP).To4(); srv != nil {
		if ip.Equal(srv) {
			return "", errors.New("That is the Alpha server's own IP")
		}
		mask := net.CIDRMask(prefix, 32)
		if !ip.Mask(mask).Equal(srv.Mask(mask)) {
			return "", fmt.Errorf("Static IP must be in the server's network (%s/%d)", srv.Mask(mask), prefix)
		}
		bcast := make(net.IP, 4)
		for i := range bcast {
			bcast[i] = srv.Mask(mask)[i] | ^mask[i]
		}
		if ip.Equal(srv.Mask(mask)) || ip.Equal(bcast) {
			return "", errors.New("Static IP cannot be the network or broadcast address")
		}
	}
	if gateway != "" && v == gateway {
		return "", errors.New("That is the gateway's IP")
	}
	if lo, hi := h.dhcpRange(); lo != nil && ipInRange(ip, lo, hi) {
		return "", fmt.Errorf("%s is inside the DHCP range %s–%s that network-booting PCs use; pick an address outside it", v, lo, hi)
	}
	var other string
	err := h.pool.QueryRow(ctx, `SELECT COALESCE(NULLIF(hostname, ''), mac) FROM os_deploy_pcs WHERE static_ip = $1 AND id <> $2`, v, pcID).Scan(&other)
	if err == nil {
		return "", fmt.Errorf("%s is already set for PC %s", v, other)
	}
	return v, nil
}

// dhcpRange is the address range of the DHCP server PCs use while installing (PXE_DHCP_RANGE,
// default 192.168.50.150-192.168.50.180 as configured in /etc/dnsmasq.d/alpha-dhcp.conf).
func (h *OSDeployHandler) dhcpRange() (net.IP, net.IP) {
	r := strings.TrimSpace(h.cfg.DHCPRange)
	if r == "" {
		return nil, nil
	}
	parts := strings.SplitN(r, "-", 2)
	if len(parts) != 2 {
		return nil, nil
	}
	lo, hi := net.ParseIP(strings.TrimSpace(parts[0])).To4(), net.ParseIP(strings.TrimSpace(parts[1])).To4()
	if lo == nil || hi == nil {
		return nil, nil
	}
	return lo, hi
}

func ipInRange(ip, lo, hi net.IP) bool {
	return bytesCompare(ip, lo) >= 0 && bytesCompare(ip, hi) <= 0
}

func bytesCompare(a, b net.IP) int {
	for i := 0; i < 4; i++ {
		if a[i] != b[i] {
			if a[i] < b[i] {
				return -1
			}
			return 1
		}
	}
	return 0
}

// keyForInstall returns the product key for a PC that is downloading its answer file: its own
// key, or the next free one from the pool (assigned to it now). "" when the pool is empty.
func (h *OSDeployHandler) keyForInstall(ctx context.Context, pcID int64) string {
	var k string
	err := h.pool.QueryRow(ctx, `UPDATE os_deploy_keys SET used_at = COALESCE(used_at, NOW())
		WHERE pc_id = $1 RETURNING product_key`, pcID).Scan(&k)
	if err == nil {
		return k
	}
	err = h.pool.QueryRow(ctx, `UPDATE os_deploy_keys SET pc_id = $1, used_at = NOW()
		WHERE id = (SELECT id FROM os_deploy_keys WHERE pc_id IS NULL AND used_at IS NULL
		            ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED)
		RETURNING product_key`, pcID).Scan(&k)
	if err != nil {
		return ""
	}
	return k
}

type osDeployKey struct {
	ID        int64      `json:"id"`
	Key       string     `json:"key"` // masked
	Label     string     `json:"label"`
	PCID      *int64     `json:"pcId"`
	PCName    string     `json:"pcName"`
	PCMAC     string     `json:"pcMac"`
	UsedAt    *time.Time `json:"usedAt"`
	CreatedAt time.Time  `json:"createdAt"`
}

// ListKeys handles GET /api/v1/os-deploy/keys.
func (h *OSDeployHandler) ListKeys(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	ctx := c.Request().Context()
	s, _ := h.loadSettings(ctx)
	rows, err := h.pool.Query(ctx, `SELECT k.id, k.product_key, k.label, k.pc_id, COALESCE(p.hostname, ''), COALESCE(p.mac, ''),
		k.used_at, k.created_at
		FROM os_deploy_keys k LEFT JOIN os_deploy_pcs p ON p.id = k.pc_id
		ORDER BY (k.used_at IS NOT NULL), (k.pc_id IS NOT NULL), k.id`)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load product keys")
	}
	defer rows.Close()
	list := []osDeployKey{}
	free, assigned, used := 0, 0, 0
	for rows.Next() {
		var k osDeployKey
		var raw, host, mac string
		if err := rows.Scan(&k.ID, &raw, &k.Label, &k.PCID, &host, &mac, &k.UsedAt, &k.CreatedAt); err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to load product keys")
		}
		k.Key = maskKey(raw)
		if mac != "" {
			k.PCMAC = prettyMAC(mac)
			k.PCName = computerName(s.ComputerPrefix, host, mac)
		}
		switch {
		case k.UsedAt != nil:
			used++
		case k.PCID != nil:
			assigned++
		default:
			free++
		}
		list = append(list, k)
	}
	return c.JSON(http.StatusOK, map[string]any{"data": list, "free": free, "assigned": assigned, "used": used, "total": len(list)})
}

// ImportKeys handles POST /api/v1/os-deploy/keys/import {text, label}.
func (h *OSDeployHandler) ImportKeys(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	var req struct {
		Text  string `json:"text"`
		Label string `json:"label"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if len(req.Text) > 2<<20 {
		return apiErr(c, http.StatusBadRequest, "The list is too large (2 MB max)")
	}
	label := strings.TrimSpace(req.Label)
	if len(label) > 80 {
		label = label[:80]
	}
	keys := parseKeys(req.Text)
	if len(keys) == 0 {
		return apiErr(c, http.StatusBadRequest, "No product keys found. Each key must look like XXXXX-XXXXX-XXXXX-XXXXX-XXXXX")
	}
	if len(keys) > 5000 {
		return apiErr(c, http.StatusBadRequest, "At most 5000 keys at once")
	}
	ctx := c.Request().Context()
	added := 0
	for _, k := range keys {
		tag, err := h.pool.Exec(ctx, `INSERT INTO os_deploy_keys (product_key, label) VALUES ($1, $2) ON CONFLICT (product_key) DO NOTHING`, k, label)
		if err != nil {
			return apiErr(c, http.StatusInternalServerError, "Failed to save product keys")
		}
		added += int(tag.RowsAffected())
	}
	return c.JSON(http.StatusOK, map[string]int{"found": len(keys), "added": added, "duplicates": len(keys) - added})
}

// DeleteKey handles DELETE /api/v1/os-deploy/keys/:id.
func (h *OSDeployHandler) DeleteKey(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	id, err := strconv.ParseInt(c.Param("id"), 10, 64)
	if err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid id")
	}
	tag, err := h.pool.Exec(c.Request().Context(), `DELETE FROM os_deploy_keys WHERE id = $1 AND used_at IS NULL`, id)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to remove the key")
	}
	if tag.RowsAffected() == 0 {
		return apiErr(c, http.StatusConflict, "Key not found, or already given to Windows Setup (a used key is kept as a record)")
	}
	return c.NoContent(http.StatusNoContent)
}

// assignKey gives key keyID to PC pcID (0 = take the PC's unused key back into the pool).
func (h *OSDeployHandler) assignKey(ctx context.Context, pcID, keyID int64) error {
	tx, err := h.pool.Begin(ctx)
	if err != nil {
		return err
	}
	defer tx.Rollback(ctx)
	var usedHere bool
	_ = tx.QueryRow(ctx, `SELECT EXISTS (SELECT 1 FROM os_deploy_keys WHERE pc_id = $1 AND used_at IS NOT NULL)`, pcID).Scan(&usedHere)
	if usedHere {
		return errors.New("This PC already received its product key during install; it cannot be changed here")
	}
	if _, err := tx.Exec(ctx, `UPDATE os_deploy_keys SET pc_id = NULL WHERE pc_id = $1 AND used_at IS NULL`, pcID); err != nil {
		return err
	}
	if keyID > 0 {
		tag, err := tx.Exec(ctx, `UPDATE os_deploy_keys SET pc_id = $1 WHERE id = $2 AND pc_id IS NULL AND used_at IS NULL`, pcID, keyID)
		if err != nil {
			var pe *pgconn.PgError
			if errors.As(err, &pe) && pe.Code == "23505" {
				return errors.New("That key is already assigned to another PC")
			}
			return err
		}
		if tag.RowsAffected() == 0 {
			return errors.New("That key is already assigned to another PC or was used")
		}
	}
	return tx.Commit(ctx)
}

// pcKeyInfo returns the masked key and its state for a PC ("" when none).
func (h *OSDeployHandler) pcKeyInfo(ctx context.Context, pcID int64) (id int64, masked string, used bool) {
	var raw string
	var usedAt *time.Time
	if err := h.pool.QueryRow(ctx, `SELECT id, product_key, used_at FROM os_deploy_keys WHERE pc_id = $1`, pcID).
		Scan(&id, &raw, &usedAt); err != nil {
		if !errors.Is(err, pgx.ErrNoRows) {
			return 0, "", false
		}
		return 0, "", false
	}
	return id, maskKey(raw), usedAt != nil
}
