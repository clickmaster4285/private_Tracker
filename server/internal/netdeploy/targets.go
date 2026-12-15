// Package netdeploy finds PCs on the office network and installs the tracker on them.
//
//	targets.go         "10.60.20.x, 10.60.21.0/24, 10.60.22.5-40" → list of addresses
//	probe.go           is the PC switched on, which admin ports answer, its name
//	remote_windows.go  admin connection to one PC: is the tracker there, copy + run the installer
//
// Only private (office) IPv4 addresses are ever accepted.
package netdeploy

import (
	"encoding/binary"
	"fmt"
	"net/netip"
	"sort"
	"strconv"
	"strings"
)

// MaxTargets is the most addresses one scan may cover (sixteen /24 networks).
const MaxTargets = 4096

// ParseTargets turns what the admin typed into addresses. Accepted, separated by commas,
// spaces or new lines:
//
//	10.60.20.x   10.60.20.*      the whole 10.60.20.1 … 10.60.20.254 network
//	10.60.20.0/24                the same, as a network (/20 … /32)
//	10.60.20.10-50               a range inside one network
//	10.60.20.10-10.60.21.20      a range across networks
//	10.60.20.11                  one PC
func ParseTargets(input string) ([]netip.Addr, error) {
	fields := strings.FieldsFunc(input, func(r rune) bool {
		return r == ',' || r == ';' || r == ' ' || r == '\n' || r == '\r' || r == '\t'
	})
	if len(fields) == 0 {
		return nil, fmt.Errorf("type at least one network, for example 10.60.20.x")
	}
	seen := map[uint32]struct{}{}
	add := func(from, to uint32, skipEdges bool) error {
		if to < from {
			from, to = to, from
		}
		if uint64(to)-uint64(from)+1 > MaxTargets {
			return fmt.Errorf("too many addresses in one entry (most %d)", MaxTargets)
		}
		for v := from; ; v++ {
			last := byte(v)
			if !(skipEdges && (last == 0 || last == 255)) {
				seen[v] = struct{}{}
			}
			if v == to {
				break
			}
		}
		if len(seen) > MaxTargets {
			return fmt.Errorf("too many addresses (most %d per scan)", MaxTargets)
		}
		return nil
	}

	for _, f := range fields {
		low := strings.ToLower(f)
		switch {
		case strings.HasSuffix(low, ".x") || strings.HasSuffix(low, ".*"):
			base, err := netip.ParseAddr(low[:len(low)-1] + "0")
			if err != nil || !base.Is4() {
				return nil, fmt.Errorf("%q is not a network like 10.60.20.x", f)
			}
			if err := checkPrivate(base); err != nil {
				return nil, err
			}
			n := toU32(base)
			if err := add(n+1, n+254, false); err != nil {
				return nil, err
			}
		case strings.Contains(low, "/"):
			p, err := netip.ParsePrefix(low)
			if err != nil || !p.Addr().Is4() {
				return nil, fmt.Errorf("%q is not a network like 10.60.20.0/24", f)
			}
			if p.Bits() < 20 {
				return nil, fmt.Errorf("%q is too large: the biggest network per entry is /20", f)
			}
			p = p.Masked()
			if err := checkPrivate(p.Addr()); err != nil {
				return nil, err
			}
			from := toU32(p.Addr())
			to := from + (uint32(1)<<(32-p.Bits()) - 1)
			if err := add(from, to, p.Bits() <= 30); err != nil {
				return nil, err
			}
		case strings.Contains(low, "-"):
			parts := strings.SplitN(low, "-", 2)
			a, err := netip.ParseAddr(parts[0])
			if err != nil || !a.Is4() {
				return nil, fmt.Errorf("%q is not a range like 10.60.20.10-50", f)
			}
			var b netip.Addr
			if n, convErr := strconv.Atoi(parts[1]); convErr == nil {
				if n < 0 || n > 255 {
					return nil, fmt.Errorf("%q is not a range like 10.60.20.10-50", f)
				}
				o := a.As4()
				o[3] = byte(n)
				b = netip.AddrFrom4(o)
			} else if b, err = netip.ParseAddr(parts[1]); err != nil || !b.Is4() {
				return nil, fmt.Errorf("%q is not a range like 10.60.20.10-50", f)
			}
			if err := checkPrivate(a); err != nil {
				return nil, err
			}
			if err := checkPrivate(b); err != nil {
				return nil, err
			}
			if err := add(toU32(a), toU32(b), false); err != nil {
				return nil, err
			}
		default:
			a, err := netip.ParseAddr(low)
			if err != nil || !a.Is4() {
				return nil, fmt.Errorf("%q is not an address. Examples: 10.60.20.x, 10.60.20.0/24, 10.60.20.10-50, 10.60.20.11", f)
			}
			if err := checkPrivate(a); err != nil {
				return nil, err
			}
			if err := add(toU32(a), toU32(a), false); err != nil {
				return nil, err
			}
		}
	}

	out := make([]uint32, 0, len(seen))
	for v := range seen {
		out = append(out, v)
	}
	sort.Slice(out, func(i, j int) bool { return out[i] < out[j] })
	addrs := make([]netip.Addr, len(out))
	for i, v := range out {
		addrs[i] = fromU32(v)
	}
	return addrs, nil
}

// ParseIP accepts one private IPv4 address (used for the PCs picked on the page).
func ParseIP(s string) (netip.Addr, error) {
	a, err := netip.ParseAddr(strings.TrimSpace(s))
	if err != nil || !a.Is4() {
		return netip.Addr{}, fmt.Errorf("%q is not an address", s)
	}
	if err := checkPrivate(a); err != nil {
		return netip.Addr{}, err
	}
	return a, nil
}

// IPNumber is the address as a number, for sorting lists the way people read them.
func IPNumber(a netip.Addr) int64 { return int64(toU32(a)) }

func checkPrivate(a netip.Addr) error {
	if !a.IsPrivate() {
		return fmt.Errorf("%s is not an office (private) address: only 10.x.x.x, 172.16-31.x.x and 192.168.x.x are allowed", a)
	}
	return nil
}

func toU32(a netip.Addr) uint32 {
	b := a.As4()
	return binary.BigEndian.Uint32(b[:])
}

func fromU32(v uint32) netip.Addr {
	var b [4]byte
	binary.BigEndian.PutUint32(b[:], v)
	return netip.AddrFrom4(b)
}
