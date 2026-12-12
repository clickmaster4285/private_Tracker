// Package pxe makes the API a network-boot (PXE) server for the OS Deployment page.
//
//   - ProxyDHCP (UDP 67 + 4011): answers ONLY PXE boot requests (DHCP option 60 "PXEClient").
//     It never hands out IP addresses — the office router keeps doing that — it only tells the
//     PC which boot program to load and from where. Every packet is checked against a Decider,
//     so PCs the tracker already knows (and ignored PCs) get no answer and start from their disk.
//   - TFTP (UDP 69): sends the iPXE boot program (a few hundred KB), read-only, from one folder.
//   - Wake-on-LAN magic packets.
//
// After iPXE starts it downloads everything else over plain HTTP from the API
// (handlers/os_deploy_handler.go).
package pxe

import (
	"bytes"
	"context"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"log"
	"net"
	"strings"
	"sync"
	"time"
)

// Client describes a PC asking to network-boot.
type Client struct {
	MAC      string // 12 lowercase hex digits
	Arch     uint16 // DHCP option 93: 0 = BIOS, 7/9 = x64 UEFI
	IsIPXE   bool   // second stage: iPXE itself is asking (user class "iPXE")
	ClientIP string
}

// Platform is "efi" or "pcbios".
func (c Client) Platform() string {
	if c.Arch == 0 {
		return "pcbios"
	}
	return "efi"
}

// Decider decides per request whether to answer and what boot file to give.
// Return "" to stay silent (the PC then boots from its disk / next boot option).
type Decider func(ctx context.Context, c Client) (bootFile string)

const (
	dhcpDiscover = 1
	dhcpOffer    = 2
	dhcpRequest  = 3
	dhcpAck      = 5
	dhcpInform   = 8
)

var magicCookie = []byte{99, 130, 83, 99}

type dhcpPacket struct {
	raw     []byte
	op      byte
	xid     []byte
	flags   []byte
	ciaddr  net.IP
	giaddr  net.IP
	chaddr  []byte
	options map[byte][]byte
}

func parseDHCP(b []byte) (*dhcpPacket, error) {
	if len(b) < 240 || !bytes.Equal(b[236:240], magicCookie) {
		return nil, errors.New("not a DHCP packet")
	}
	p := &dhcpPacket{
		raw:     b,
		op:      b[0],
		xid:     b[4:8],
		flags:   b[10:12],
		ciaddr:  net.IP(b[12:16]),
		giaddr:  net.IP(b[24:28]),
		chaddr:  b[28:44],
		options: map[byte][]byte{},
	}
	if b[1] != 1 || b[2] != 6 { // Ethernet only
		return nil, errors.New("not ethernet")
	}
	for i := 240; i < len(b); {
		code := b[i]
		if code == 0 {
			i++
			continue
		}
		if code == 255 || i+1 >= len(b) {
			break
		}
		l := int(b[i+1])
		if i+2+l > len(b) {
			break
		}
		// Options may repeat (RFC 3396): concatenate.
		p.options[code] = append(p.options[code], b[i+2:i+2+l]...)
		i += 2 + l
	}
	return p, nil
}

func (p *dhcpPacket) msgType() byte {
	if v := p.options[53]; len(v) == 1 {
		return v[0]
	}
	return 0
}

func (p *dhcpPacket) client() Client {
	c := Client{MAC: hex.EncodeToString(p.chaddr[:6]), ClientIP: p.ciaddr.String()}
	if v := p.options[93]; len(v) >= 2 {
		c.Arch = binary.BigEndian.Uint16(v[:2])
	}
	if strings.Contains(string(p.options[77]), "iPXE") || len(p.options[175]) > 0 {
		c.IsIPXE = true
	}
	return c
}

func (p *dhcpPacket) isPXE() bool {
	return strings.HasPrefix(string(p.options[60]), "PXEClient")
}

// buildReply makes an OFFER / ACK that carries only boot information (yiaddr = 0).
func buildReply(req *dhcpPacket, msgType byte, serverIP net.IP, bootFile string) []byte {
	b := make([]byte, 240, 400)
	b[0] = 2 // BOOTREPLY
	b[1], b[2] = 1, 6
	copy(b[4:8], req.xid)
	copy(b[10:12], req.flags)
	copy(b[12:16], req.ciaddr.To4())
	copy(b[20:24], serverIP.To4()) // siaddr: next server
	copy(b[24:28], req.giaddr.To4())
	copy(b[28:44], req.chaddr)
	copy(b[44:108], serverIP.String()) // sname
	copy(b[108:236], bootFile)         // file (max 127 + NUL)
	copy(b[236:240], magicCookie)
	opt := func(code byte, v []byte) {
		b = append(b, code, byte(len(v)))
		b = append(b, v...)
	}
	opt(53, []byte{msgType})
	opt(54, serverIP.To4())
	opt(60, []byte("PXEClient"))
	if uuid := req.options[97]; len(uuid) > 0 && len(uuid) <= 255 {
		opt(97, uuid)
	}
	// PXE vendor options: discovery control = 8 → "use the boot file in this packet".
	opt(43, []byte{6, 1, 8, 255})
	opt(67, []byte(bootFile))
	if strings.HasSuffix(strings.ToLower(bootFile), "bootmgfw.efi") {
		// Microsoft boot manager: where its boot configuration (BCD) is on the TFTP server.
		opt(252, []byte("\\Boot\\BCD\x00"))
	}
	b = append(b, 255)
	for len(b) < 300 { // some firmware drops replies shorter than a BOOTP minimum
		b = append(b, 0)
	}
	return b
}

// ProxyDHCP listens on UDP 67 and 4011 and answers PXE clients only.
type ProxyDHCP struct {
	ServerIP net.IP
	BindIP   string // address to bind; "" = ServerIP
	Decide   Decider
}

// Run blocks until ctx ends. Returns an error when a port cannot be opened
// (e.g. a real DHCP server runs on this machine, or not running as administrator).
func (s *ProxyDHCP) Run(ctx context.Context) error {
	bind := s.BindIP
	if bind == "" {
		bind = s.ServerIP.String()
	}
	bindIP := net.ParseIP(bind)
	c67, err := listenDHCP(ctx, bindIP, 67)
	if err != nil {
		return err
	}
	c4011, err := listenDHCP(ctx, bindIP, 4011)
	if err != nil {
		c67.Close()
		return err
	}
	go func() {
		<-ctx.Done()
		c67.Close()
		c4011.Close()
	}()
	go s.serve(ctx, c4011, true)
	s.serve(ctx, c67, false)
	return nil
}

func (s *ProxyDHCP) serve(ctx context.Context, conn *net.UDPConn, port4011 bool) {
	buf := make([]byte, 1500)
	for {
		n, from, err := conn.ReadFromUDP(buf)
		if err != nil {
			if ctx.Err() != nil {
				return
			}
			var ne net.Error
			if errors.As(err, &ne) && ne.Timeout() {
				continue
			}
			// Windows reports ICMP "port unreachable" from an earlier send as a read error.
			time.Sleep(50 * time.Millisecond)
			continue
		}
		pkt := make([]byte, n)
		copy(pkt, buf[:n])
		p, err := parseDHCP(pkt)
		if err != nil || p.op != 1 || !p.isPXE() {
			continue
		}
		mt := p.msgType()
		var reply byte
		switch {
		case port4011 && (mt == dhcpRequest || mt == dhcpInform):
			reply = dhcpAck
		case !port4011 && mt == dhcpDiscover:
			reply = dhcpOffer
		case !port4011 && mt == dhcpRequest:
			// Only when the client addressed us (option 54 = our IP) and is not taking an
			// address lease (option 50): a real DHCP server on this same machine (dnsmasq)
			// shares our IP, and an ACK with yiaddr=0 to its lease REQUEST makes the PC
			// DECLINE the address.
			if _, lease := p.options[50]; lease {
				break
			}
			if sid := p.options[54]; len(sid) == 4 && net.IP(sid).Equal(s.ServerIP) {
				reply = dhcpAck
			}
		}
		if reply == 0 {
			continue
		}
		cl := p.client()
		dctx, cancel := context.WithTimeout(ctx, 2*time.Second)
		boot := s.Decide(dctx, cl)
		cancel()
		if seenRecently(cl.MAC + boot) {
			// already logged this PC + answer in the last 30 s
		} else if boot == "" {
			log.Printf("[pxe] network-boot request from %s (arch %d, from %s) — not answered (tracked PC, ignored/finished, disk has data, or network boot off)", cl.MAC, cl.Arch, from)
		} else {
			log.Printf("[pxe] network-boot request from %s (arch %d, from %s) — sending %s", cl.MAC, cl.Arch, from, boot)
		}
		if boot == "" {
			continue
		}
		out := buildReply(p, reply, s.ServerIP, boot)
		dst := &net.UDPAddr{IP: net.IPv4bcast, Port: 68}
		switch {
		case port4011:
			dst = from // unicast back to the asking port
		case !p.giaddr.Equal(net.IPv4zero) && p.giaddr.To4() != nil:
			dst = &net.UDPAddr{IP: p.giaddr, Port: 67} // via relay
		}
		if _, err := conn.WriteToUDP(out, dst); err != nil {
			log.Printf("[pxe] dhcp reply to %s failed: %v", cl.MAC, err)
		}
	}
}

var (
	seenMu  sync.Mutex
	seenLog = map[string]time.Time{}
)

// seenRecently keeps the log to one line per PC + answer every 30 s (PCs retry several times).
func seenRecently(key string) bool {
	seenMu.Lock()
	defer seenMu.Unlock()
	now := time.Now()
	if t, ok := seenLog[key]; ok && now.Sub(t) < 30*time.Second {
		return true
	}
	if len(seenLog) > 1000 {
		seenLog = map[string]time.Time{}
	}
	seenLog[key] = now
	return false
}
