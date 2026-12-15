package netdeploy

import (
	"context"
	"encoding/binary"
	"fmt"
	"net"
	"net/netip"
	"strings"
	"time"
)

// NetBIOSInfo is what a Windows PC says about itself on UDP 137 (the same answer as `nbtstat -A`).
// It works on PCs that have no DNS record, which is most office PCs.
type NetBIOSInfo struct {
	Name      string // computer name
	Workgroup string // workgroup or domain (short name)
	MAC       string // "AA-BB-CC-DD-EE-FF" ("" when the PC sends zeros)
	User      string // a signed-in user, when the PC still announces one (old Windows only)
}

// nbstatRequest builds a NetBIOS node-status query for the wildcard name "*".
func nbstatRequest(id uint16) []byte {
	b := make([]byte, 0, 50)
	b = binary.BigEndian.AppendUint16(b, id)
	b = append(b, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0) // flags 0, 1 question
	b = append(b, 0x20)
	name := make([]byte, 16)
	name[0] = '*'
	for _, c := range name {
		b = append(b, 'A'+(c>>4), 'A'+(c&0x0f))
	}
	b = append(b, 0)
	b = append(b, 0x00, 0x21, 0x00, 0x01) // type NBSTAT, class IN
	return b
}

// parseNBStat reads a node-status reply. Exported for tests through ParseNBStat.
func parseNBStat(p []byte) (NetBIOSInfo, error) {
	var info NetBIOSInfo
	if len(p) < 12 {
		return info, fmt.Errorf("short reply")
	}
	i := 12
	switch {
	case i < len(p) && p[i] == 0x20:
		i += 34
	case i < len(p) && p[i]&0xc0 == 0xc0:
		i += 2
	default:
		return info, fmt.Errorf("unexpected name")
	}
	i += 10 // type, class, ttl, rdlength
	if i >= len(p) {
		return info, fmt.Errorf("short reply")
	}
	n := int(p[i])
	i++
	for k := 0; k < n; k++ {
		if i+18 > len(p) {
			return info, fmt.Errorf("short name table")
		}
		name := strings.TrimRight(string(p[i:i+15]), " \x00")
		suffix := p[i+15]
		flags := binary.BigEndian.Uint16(p[i+16 : i+18])
		group := flags&0x8000 != 0
		i += 18
		switch {
		case suffix == 0x00 && !group && info.Name == "":
			info.Name = name
		case suffix == 0x00 && group && info.Workgroup == "":
			info.Workgroup = name
		case suffix == 0x03 && !group && info.User == "" && !strings.EqualFold(name, info.Name):
			info.User = name
		}
	}
	if i+6 <= len(p) {
		mac := p[i : i+6]
		zero := true
		for _, x := range mac {
			if x != 0 {
				zero = false
			}
		}
		if !zero {
			info.MAC = fmt.Sprintf("%02X-%02X-%02X-%02X-%02X-%02X", mac[0], mac[1], mac[2], mac[3], mac[4], mac[5])
		}
	}
	return info, nil
}

// QueryNetBIOS asks one PC for its NetBIOS name table. A PC with file sharing switched off or
// UDP 137 blocked does not answer; that is not an error worth showing.
func QueryNetBIOS(ctx context.Context, ip netip.Addr, timeout time.Duration) (NetBIOSInfo, bool) {
	conn, err := net.DialUDP("udp4", nil, net.UDPAddrFromAddrPort(netip.AddrPortFrom(ip, 137)))
	if err != nil {
		return NetBIOSInfo{}, false
	}
	defer conn.Close()
	deadline := time.Now().Add(timeout)
	if d, ok := ctx.Deadline(); ok && d.Before(deadline) {
		deadline = d
	}
	_ = conn.SetDeadline(deadline)
	id := uint16(time.Now().UnixNano())
	if _, err := conn.Write(nbstatRequest(id)); err != nil {
		return NetBIOSInfo{}, false
	}
	buf := make([]byte, 1500)
	for {
		n, err := conn.Read(buf)
		if err != nil {
			return NetBIOSInfo{}, false
		}
		if n >= 2 && binary.BigEndian.Uint16(buf[:2]) == id {
			info, err := parseNBStat(buf[:n])
			return info, err == nil
		}
	}
}
