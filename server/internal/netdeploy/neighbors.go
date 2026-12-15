package netdeploy

import (
	"context"
	"os/exec"
	"runtime"
	"strings"
	"time"
)

// ReachableNeighbors returns the PCs on the server's own networks (same LAN segment) whose
// network card answered ARP in the last few seconds: IP → MAC ("AA-BB-CC-DD-EE-FF").
//
// A Windows PC whose firewall drops ping and every port still answers ARP — it cannot be
// switched off — so after a scan has sent traffic to every address, "Reachable" neighbours are
// PCs that are switched on even when nothing else answered. Only directly connected networks
// have neighbours; PCs behind a router never appear here.
//
// Only the "Reachable" state counts (confirmed within the last ~30 s). "Stale" entries can belong
// to a PC switched off minutes ago, so they are ignored.
func ReachableNeighbors(ctx context.Context) map[string]string {
	cctx, cancel := context.WithTimeout(ctx, 8*time.Second)
	defer cancel()
	var out []byte
	var err error
	if runtime.GOOS == "windows" {
		out, err = exec.CommandContext(cctx, "powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
			`Get-NetNeighbor -AddressFamily IPv4 -State Reachable -ErrorAction SilentlyContinue | `+
				`ForEach-Object { "$($_.IPAddress) $($_.LinkLayerAddress)" }`).Output()
	} else {
		out, err = exec.CommandContext(cctx, "ip", "-4", "neigh", "show", "nud", "reachable").Output()
	}
	if err != nil {
		return nil
	}
	return parseNeighbors(string(out))
}

func parseNeighbors(text string) map[string]string {
	res := map[string]string{}
	for _, line := range strings.Split(text, "\n") {
		ip := arpIPRe.FindString(line)
		mac := arpMACRe.FindString(line)
		if ip == "" || mac == "" {
			continue
		}
		mac = strings.ToUpper(strings.ReplaceAll(mac, ":", "-"))
		if mac == "00-00-00-00-00-00" || mac == "FF-FF-FF-FF-FF-FF" || strings.HasPrefix(mac, "01-00-5E") {
			continue
		}
		res[ip] = mac
	}
	return res
}
