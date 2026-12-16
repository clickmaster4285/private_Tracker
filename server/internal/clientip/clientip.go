// Package clientip works out which PC a web request really comes from, and whether that
// address is inside an allowed list.
//
// Echo's c.RealIP() believes the first X-Forwarded-For entry from anybody, so a caller can
// type any address it likes. That is fine for a log line; it is not fine for "only these PCs
// may sign in". Here a forwarded address is believed only when the TCP connection itself
// comes from a proxy we trust (this server's own addresses — nginx / the Next.js web server
// run on it — plus TRUSTED_PROXIES), and the list is read from the right: the last address
// that is not one of our proxies is the client.
package clientip

import (
	"fmt"
	"net"
	"net/http"
	"net/netip"
	"strings"
	"sync"
	"time"
)

// Resolver holds the trusted proxies.
type Resolver struct {
	extra []netip.Prefix

	mu      sync.Mutex
	own     map[netip.Addr]bool
	ownRead time.Time
}

// New builds a resolver; trusted is a comma-separated list of extra proxy addresses / CIDRs.
func New(trusted string) (*Resolver, error) {
	r := &Resolver{}
	for _, part := range strings.Split(trusted, ",") {
		if part = strings.TrimSpace(part); part == "" {
			continue
		}
		p, err := ParseNetwork(part)
		if err != nil {
			return nil, fmt.Errorf("TRUSTED_PROXIES %q: %w", part, err)
		}
		r.extra = append(r.extra, p)
	}
	return r, nil
}

// ParseNetwork reads "10.60.10.21" or "10.60.10.0/24" (IPv4 or IPv6).
func ParseNetwork(s string) (netip.Prefix, error) {
	s = strings.TrimSpace(s)
	if strings.Contains(s, "/") {
		p, err := netip.ParsePrefix(s)
		if err != nil {
			return netip.Prefix{}, fmt.Errorf("not an address range")
		}
		return netip.PrefixFrom(p.Addr().Unmap(), p.Bits()).Masked(), nil
	}
	a, err := netip.ParseAddr(s)
	if err != nil {
		return netip.Prefix{}, fmt.Errorf("not an address")
	}
	a = a.Unmap()
	return netip.PrefixFrom(a, a.BitLen()), nil
}

func parseAddr(s string) (netip.Addr, bool) {
	s = strings.TrimSpace(s)
	if host, _, err := net.SplitHostPort(s); err == nil {
		s = host
	}
	s = strings.Trim(s, "[]")
	if i := strings.IndexByte(s, '%'); i >= 0 { // IPv6 zone
		s = s[:i]
	}
	a, err := netip.ParseAddr(s)
	if err != nil {
		return netip.Addr{}, false
	}
	return a.Unmap(), true
}

// ownAddrs = every address of this machine (re-read every minute: DHCP, cable changes).
func (r *Resolver) ownAddrs() map[netip.Addr]bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.own != nil && time.Since(r.ownRead) < time.Minute {
		return r.own
	}
	own := map[netip.Addr]bool{}
	if addrs, err := net.InterfaceAddrs(); err == nil {
		for _, a := range addrs {
			if ipn, ok := a.(*net.IPNet); ok {
				if ip, ok := netip.AddrFromSlice(ipn.IP); ok {
					own[ip.Unmap()] = true
				}
			}
		}
	}
	r.own, r.ownRead = own, time.Now()
	return own
}

// IsLocal reports whether the address is this server itself.
func (r *Resolver) IsLocal(a netip.Addr) bool {
	return a.IsValid() && (a.IsLoopback() || r.ownAddrs()[a])
}

func (r *Resolver) trustedProxy(a netip.Addr) bool {
	if r.IsLocal(a) {
		return true
	}
	for _, p := range r.extra {
		if p.Contains(a) {
			return true
		}
	}
	return false
}

// FromRequest returns the client's address. An invalid Addr means it could not be read.
func (r *Resolver) FromRequest(req *http.Request) netip.Addr {
	peer, ok := parseAddr(req.RemoteAddr)
	if !ok {
		return netip.Addr{}
	}
	if !r.trustedProxy(peer) {
		return peer // a direct connection: forwarded headers are whatever the caller typed
	}
	var chain []string
	for _, h := range req.Header.Values("X-Forwarded-For") {
		chain = append(chain, strings.Split(h, ",")...)
	}
	for i := len(chain) - 1; i >= 0; i-- {
		a, ok := parseAddr(chain[i])
		if !ok {
			return peer // garbage in the chain: believe nothing left of it
		}
		if !r.trustedProxy(a) {
			return a
		}
		peer = a
	}
	if a, ok := parseAddr(req.Header.Get("X-Real-IP")); ok && len(chain) == 0 {
		return a
	}
	return peer // every hop is ours: the request started on this server
}

// InAny reports whether a is inside one of the networks.
func InAny(a netip.Addr, nets []netip.Prefix) bool {
	if !a.IsValid() {
		return false
	}
	for _, p := range nets {
		if p.Contains(a) {
			return true
		}
	}
	return false
}
