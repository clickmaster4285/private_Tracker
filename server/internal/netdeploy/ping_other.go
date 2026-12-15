//go:build !windows

package netdeploy

import (
	"net/netip"
	"time"
)

// ping is not available off Windows without extra rights; the port checks still find PCs.
func ping(netip.Addr, time.Duration) (int, bool) { return -1, false }
