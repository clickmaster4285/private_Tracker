package netdeploy

import (
	"context"
	"os/exec"
	"regexp"
	"strings"
	"time"
)

var (
	arpIPRe  = regexp.MustCompile(`\b(\d{1,3}(?:\.\d{1,3}){3})\b`)
	arpMACRe = regexp.MustCompile(`\b([0-9A-Fa-f]{2}[-:]){5}[0-9A-Fa-f]{2}\b`)
)

// ARPTable reads the server's own neighbour cache (`arp -a`) as IP → MAC ("AA-BB-CC-DD-EE-FF").
// After a scan it holds every PC on the server's own subnets that answered, which gives a MAC
// even for PCs that do not answer NetBIOS. PCs behind a router are never in it.
func ARPTable(ctx context.Context) map[string]string {
	cctx, cancel := context.WithTimeout(ctx, 5*time.Second)
	defer cancel()
	out, err := exec.CommandContext(cctx, "arp", "-a").Output()
	if err != nil {
		return nil
	}
	return parseARP(string(out))
}

func parseARP(text string) map[string]string {
	res := map[string]string{}
	for _, line := range strings.Split(text, "\n") {
		ip := arpIPRe.FindString(line)
		mac := arpMACRe.FindString(line)
		if ip == "" || mac == "" {
			continue
		}
		mac = strings.ToUpper(strings.ReplaceAll(mac, ":", "-"))
		if mac == "FF-FF-FF-FF-FF-FF" || mac == "00-00-00-00-00-00" || strings.HasPrefix(mac, "01-00-5E") {
			continue // broadcast / multicast entries
		}
		res[ip] = mac
	}
	return res
}
