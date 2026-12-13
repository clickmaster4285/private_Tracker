package handlers

import (
	"context"
	"net"
	"strings"
)

// normalizeMAC folds separators so "38-a7-46-…" and "38:A7:46:…" compare equal.
func normalizeMAC(mac string) string {
	s := strings.ToUpper(strings.TrimSpace(mac))
	s = strings.ReplaceAll(s, "-", ":")
	s = strings.ReplaceAll(s, ".", ":")
	return s
}

// lanIPv4s returns the IPv4 addresses from a comma-separated list, skipping
// loopback / empty. Used so one PC can exclusively claim its LAN addresses.
func lanIPv4s(ipsCSV string) []string {
	out := make([]string, 0, 4)
	seen := map[string]bool{}
	for _, raw := range splitIPs(ipsCSV) {
		ip := strings.TrimSpace(raw)
		if ip == "" || seen[ip] {
			continue
		}
		parsed := net.ParseIP(ip)
		if parsed == nil || parsed.To4() == nil || parsed.IsLoopback() {
			continue
		}
		seen[ip] = true
		out = append(out, ip)
	}
	return out
}

// claimLANAddresses makes this PC the only machines row that shows these IPs.
// DHCP reuse used to leave the old address on a stale row, so admins assigned
// employees to the wrong PC that still listed the live IP.
func (h *MachineHandler) claimLANAddresses(ctx context.Context, machineUUID, ipsCSV string) {
	ips := lanIPv4s(ipsCSV)
	if machineUUID == "" || len(ips) == 0 {
		return
	}
	_, _ = h.pool.Exec(ctx, `
		UPDATE machines m
		SET ip_addresses = COALESCE((
			SELECT string_agg(trim(x), ',' ORDER BY ord)
			FROM unnest(string_to_array(m.ip_addresses, ',')) WITH ORDINALITY AS t(x, ord)
			WHERE trim(x) <> '' AND NOT (trim(x) = ANY($2::text[]))
		), '')
		WHERE m.id <> $1::uuid
		  AND EXISTS (
			SELECT 1 FROM unnest(string_to_array(m.ip_addresses, ',')) AS x
			WHERE trim(x) = ANY($2::text[])
		  )`, machineUUID, ips)
}

// retireSameMAC deletes older machines rows for the same NIC (Windows reinstall
// mints a new MachineGuid → new machine_id while MAC stays). Live assignments
// that the keeper does not already hold are moved over first.
func (h *MachineHandler) retireSameMAC(ctx context.Context, machineUUID, mac string) {
	mac = normalizeMAC(mac)
	if machineUUID == "" || mac == "" || strings.Count(mac, ":") < 5 {
		return
	}
	rows, err := h.pool.Query(ctx, `
		SELECT id::text FROM machines
		WHERE id <> $1::uuid
		  AND lower(replace(replace(mac_address, '-', ':'), '.', ':')) = lower($2)`,
		machineUUID, mac)
	if err != nil {
		return
	}
	defer rows.Close()
	var losers []string
	for rows.Next() {
		var id string
		if rows.Scan(&id) == nil && id != "" {
			losers = append(losers, id)
		}
	}
	rows.Close()
	for _, loser := range losers {
		_, _ = h.pool.Exec(ctx, `
			UPDATE machine_assignments a
			SET machine_uuid = $1::uuid, updated_at = NOW()
			WHERE a.machine_uuid = $2::uuid
			  AND a.status <> 'removed'
			  AND NOT EXISTS (
				SELECT 1 FROM machine_assignments b
				WHERE b.machine_uuid = $1::uuid
				  AND b.employee_id = a.employee_id
				  AND b.status <> 'removed'
			  )`, machineUUID, loser)
		_, _ = h.pool.Exec(ctx, `DELETE FROM machines WHERE id = $1::uuid`, loser)
		h.events.broadcast(loser)
	}
}
