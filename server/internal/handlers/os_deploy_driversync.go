package handlers

// Driver install by the tracker on PCs that are already running Windows (tracker 0.0.50+):
//
//	GET  /api/v1/machines/self/driver-plan     which driver packages this PC should have
//	POST /api/v1/machines/self/driver-report   progress: {n, i, cur, last, code}
//
// Only PCs installed through OS Deployment (their network card is in os_deploy_pcs) get a plan,
// so employee PCs of other models are never touched. The tracker's service (SYSTEM) connects to
// the read-only Windows share and runs "pnputil /add-driver <share>\alpha-drivers\<pkg>\*.inf
// /subdirs /install" per package: silent, no vendor installer that can wait for a click.

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"

	"github.com/labstack/echo/v4"
)

// machineDeployMAC returns the os_deploy_pcs MAC (12 hex) of the calling PC, or "".
func (h *OSDeployHandler) machineDeployMAC(ctx context.Context, machineUUID string) string {
	var mac string
	_ = h.pool.QueryRow(ctx, `SELECT p.mac FROM machines m
		JOIN os_deploy_pcs p ON regexp_replace(lower(m.mac_address), '[^0-9a-f]', '', 'g') LIKE '%' || p.mac || '%'
		WHERE m.id = $1 LIMIT 1`, machineUUID).Scan(&mac)
	return mac
}

// unpackedDrivers is the driver packages that are unpacked on the share, in install order.
func (h *OSDeployHandler) unpackedDrivers() []driverPkg {
	var out []driverPkg
	for _, p := range h.driverPackages() {
		dir := filepath.Join(h.cfg.SourceDir, "alpha-drivers", strings.TrimSuffix(p.Name, ".exe"))
		if fi, err := os.Stat(dir); err == nil && fi.IsDir() {
			out = append(out, p)
		}
	}
	return out
}

// MachineDriverPlan handles GET /api/v1/machines/self/driver-plan.
func (h *OSDeployHandler) MachineDriverPlan(c echo.Context) error {
	ctx := c.Request().Context()
	mac := h.machineDeployMAC(ctx, c.Get("machineUuid").(string))
	pkgs := h.unpackedDrivers()
	if mac == "" || len(pkgs) == 0 || h.cfg.SMBShare == "" {
		return c.JSON(http.StatusOK, map[string]any{"eligible": false})
	}
	type pkg struct {
		Name  string `json:"name"`  // folder under <share>\alpha-drivers
		File  string `json:"file"`  // original package file (reports use it)
		Label string `json:"label"` // shown on the page
	}
	list := make([]pkg, 0, len(pkgs))
	sum := sha256.New()
	for _, p := range pkgs {
		name := strings.TrimSuffix(p.Name, ".exe")
		label := p.Label
		if label == "" {
			label = p.Name
		}
		list = append(list, pkg{Name: name, File: p.Name, Label: label})
		sum.Write([]byte(p.Name + "\n"))
	}
	return c.JSON(http.StatusOK, map[string]any{
		"eligible": true,
		"version":  hex.EncodeToString(sum.Sum(nil))[:16], // changes when packages are added / removed
		"share":    h.cfg.SMBShare,
		"user":     h.cfg.SMBUser,
		"password": h.cfg.SMBPassword, // read-only share account, sent only to an authenticated PC
		"folder":   "alpha-drivers",
		"packages": list,
	})
}

// MachineDriverReport handles POST /api/v1/machines/self/driver-report.
func (h *OSDeployHandler) MachineDriverReport(c echo.Context) error {
	ctx := c.Request().Context()
	mac := h.machineDeployMAC(ctx, c.Get("machineUuid").(string))
	if mac == "" {
		return c.NoContent(http.StatusNoContent)
	}
	var req struct {
		N    int    `json:"n"`
		I    int    `json:"i"`
		Cur  string `json:"cur"`
		Last string `json:"last"`
		Code *int   `json:"code"`
	}
	if err := c.Bind(&req); err != nil || req.N < 1 || req.N > 200 || req.I < 0 || req.I > req.N {
		return apiErr(c, http.StatusBadRequest, "Invalid report")
	}
	if req.Cur != "" && !driverNameRe.MatchString(req.Cur) || req.Last != "" && !driverNameRe.MatchString(req.Last) {
		return apiErr(c, http.StatusBadRequest, "Invalid package name")
	}
	failed := ""
	if req.Last != "" && req.Code != nil && !driverCodeOK(*req.Code) {
		failed = req.Last + ":" + strconv.Itoa(*req.Code)
	}
	_, err := h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET
		drivers_total = $2, drivers_done = $3, drivers_current = $4,
		drivers_failed = CASE WHEN $3 = 0 AND $4 <> '' THEN ''
		                      WHEN $5 = '' THEN drivers_failed
		                      WHEN drivers_failed = '' THEN $5 ELSE drivers_failed || ',' || $5 END,
		drivers_updated_at = NOW(), updated_at = NOW()
		WHERE mac = $1`, mac, req.N, req.I, req.Cur, failed)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to save the report")
	}
	return c.NoContent(http.StatusNoContent)
}

// driverCodeOK: pnputil / DISM results that mean the package is in place.
// 0 = done, 3010 / 1641 = done (restart needed), 259 = already up to date / nothing to change.
func driverCodeOK(code int) bool {
	return code == 0 || code == 3010 || code == 1641 || code == 259
}
