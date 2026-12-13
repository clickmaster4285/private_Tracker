package handlers

// POST /api/v1/os-deploy/pcs/import — a PC plan from an Excel / CSV sheet (parsed in the browser):
//
//	{"rows": [{"mac": "38-A7-46-93-3D-F3", "hostname": "CAU-ACC-01", "staticIp": "192.168.50.21",
//	           "productKey": "XXXXX-XXXXX-XXXXX-XXXXX-XXXXX"}, ...]}
//
// Each row adds the PC (if it has not network-booted yet it waits as "planned"), sets its name and
// static IP, and adds its key to the pool assigned to that PC. Rows are applied one by one; the
// answer lists what failed and why, so a sheet with a few bad rows still imports the rest.

import (
	"context"
	"errors"
	"net/http"
	"strings"

	"github.com/labstack/echo/v4"
)

type pcImportRow struct {
	MAC        string `json:"mac"`
	Hostname   string `json:"hostname"`
	StaticIP   string `json:"staticIp"`
	ProductKey string `json:"productKey"`
}

type pcImportResult struct {
	Row   int    `json:"row"` // 1-based position in the request
	MAC   string `json:"mac"`
	OK    bool   `json:"ok"`
	New   bool   `json:"new"` // PC was not in the list before
	Error string `json:"error,omitempty"`
}

// ImportPCs handles POST /api/v1/os-deploy/pcs/import.
func (h *OSDeployHandler) ImportPCs(c echo.Context) error {
	if err := h.allowed(c); err != nil {
		return err
	}
	var req struct {
		Rows []pcImportRow `json:"rows"`
	}
	if err := c.Bind(&req); err != nil {
		return apiErr(c, http.StatusBadRequest, "Invalid request body")
	}
	if len(req.Rows) == 0 {
		return apiErr(c, http.StatusBadRequest, "The sheet has no PC rows")
	}
	if len(req.Rows) > 2000 {
		return apiErr(c, http.StatusBadRequest, "At most 2000 PCs at once")
	}
	ctx := c.Request().Context()
	s, err := h.loadSettings(ctx)
	if err != nil {
		return apiErr(c, http.StatusInternalServerError, "Failed to load settings")
	}
	out := make([]pcImportResult, 0, len(req.Rows))
	okCount, newCount := 0, 0
	for i, r := range req.Rows {
		res := pcImportResult{Row: i + 1, MAC: strings.TrimSpace(r.MAC)}
		isNew, err := h.importOne(ctx, r, s)
		if err != nil {
			res.Error = err.Error()
		} else {
			res.OK, res.New = true, isNew
			okCount++
			if isNew {
				newCount++
			}
		}
		out = append(out, res)
	}
	return c.JSON(http.StatusOK, map[string]any{"results": out, "ok": okCount, "added": newCount, "failed": len(out) - okCount})
}

func (h *OSDeployHandler) importOne(ctx context.Context, r pcImportRow, s osDeploySettings) (bool, error) {
	mac := normMAC(r.MAC)
	if mac == "" {
		return false, errors.New("MAC address missing or not 12 hex digits (e.g. 38-A7-46-93-3D-F3)")
	}
	hn := strings.ToUpper(strings.TrimSpace(r.Hostname))
	if hn != "" && (!hostnameRe.MatchString(hn) || strings.HasSuffix(hn, "-")) {
		return false, errors.New("computer name: up to 15 letters, digits or - (" + hn + ")")
	}
	key := strings.ToUpper(strings.TrimSpace(r.ProductKey))
	if key != "" {
		if ks := parseKeys(key); len(ks) != 1 || ks[0] != key {
			return false, errors.New("product key must look like XXXXX-XXXXX-XXXXX-XXXXX-XXXXX")
		}
	}

	var id int64
	var isNew bool
	if err := h.pool.QueryRow(ctx, `INSERT INTO os_deploy_pcs (mac, boot_seen) VALUES ($1, FALSE)
		ON CONFLICT (mac) DO UPDATE SET updated_at = NOW()
		RETURNING id, (xmax = 0)`, mac).Scan(&id, &isNew); err != nil {
		return false, errors.New("could not save the PC")
	}
	fail := func(err error) (bool, error) {
		if isNew { // do not leave half-imported new PCs behind
			_, _ = h.pool.Exec(ctx, `DELETE FROM os_deploy_pcs WHERE id = $1 AND boot_seen = FALSE`, id)
		}
		return false, err
	}
	if hn != "" {
		var other string
		if err := h.pool.QueryRow(ctx, `SELECT mac FROM os_deploy_pcs WHERE upper(hostname) = $1 AND id <> $2 LIMIT 1`, hn, id).Scan(&other); err == nil {
			return fail(errors.New("name " + hn + " is already used by PC " + prettyMAC(other)))
		}
	}
	ip, err := h.validStaticIP(ctx, r.StaticIP, id, s.StaticPrefix, s.StaticGateway)
	if err != nil {
		return fail(err)
	}
	if key != "" {
		var keyID int64
		var holder *int64
		var used bool
		if err := h.pool.QueryRow(ctx, `INSERT INTO os_deploy_keys (product_key, label) VALUES ($1, 'Imported with PC list')
			ON CONFLICT (product_key) DO UPDATE SET product_key = EXCLUDED.product_key
			RETURNING id, pc_id, used_at IS NOT NULL`, key).Scan(&keyID, &holder, &used); err != nil {
			return fail(errors.New("could not save the product key"))
		}
		if holder == nil || *holder != id {
			if used || holder != nil {
				return fail(errors.New("product key " + maskKey(key) + " is already given to another PC"))
			}
			if err := h.assignKey(ctx, id, keyID); err != nil {
				return fail(err)
			}
		}
	}
	if _, err := h.pool.Exec(ctx, `UPDATE os_deploy_pcs SET
		hostname = CASE WHEN $2 <> '' THEN $2 ELSE hostname END,
		static_ip = CASE WHEN $3 <> '' THEN $3 ELSE static_ip END,
		updated_at = NOW() WHERE id = $1`, id, hn, ip); err != nil {
		return fail(errors.New("static IP " + ip + " is already set for another PC"))
	}
	return isNew, nil
}
