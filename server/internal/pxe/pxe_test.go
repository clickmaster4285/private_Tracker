package pxe

import (
	"bytes"
	"context"
	"encoding/binary"
	"net"
	"os"
	"path/filepath"
	"strconv"
	"testing"
	"time"
)

func discoverPacket(mac []byte, arch uint16, userClass string) []byte {
	b := make([]byte, 240)
	b[0], b[1], b[2] = 1, 1, 6
	copy(b[4:8], []byte{1, 2, 3, 4})
	copy(b[10:12], []byte{0x80, 0})
	copy(b[28:], mac)
	copy(b[236:], magicCookie)
	b = append(b, 53, 1, dhcpDiscover)
	b = append(b, 60, 32)
	b = append(b, []byte("PXEClient:Arch:00007:UNDI:003016")...)
	b = append(b, 93, 2, byte(arch>>8), byte(arch))
	if userClass != "" {
		b = append(b, 77, byte(len(userClass)))
		b = append(b, userClass...)
	}
	b = append(b, 97, 17, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16)
	return append(b, 255)
}

func TestParseAndReply(t *testing.T) {
	mac := []byte{0x00, 0x1a, 0x2b, 0x3c, 0x4d, 0x5e}
	p, err := parseDHCP(discoverPacket(mac, 7, ""))
	if err != nil {
		t.Fatal(err)
	}
	if !p.isPXE() || p.msgType() != dhcpDiscover {
		t.Fatal("not recognised as PXE discover")
	}
	c := p.client()
	if c.MAC != "001a2b3c4d5e" || c.Arch != 7 || c.IsIPXE || c.Platform() != "efi" {
		t.Fatalf("client = %+v", c)
	}
	srv := net.IPv4(192, 168, 50, 248)
	out := buildReply(p, dhcpOffer, srv, "snponly.efi")
	r, err := parseDHCP(out)
	if err != nil {
		t.Fatal(err)
	}
	if out[0] != 2 || !bytes.Equal(out[4:8], []byte{1, 2, 3, 4}) || !net.IP(out[20:24]).Equal(srv) {
		t.Fatal("bad header")
	}
	if !net.IP(out[16:20]).Equal(net.IPv4zero.To4()) {
		t.Fatal("proxyDHCP must never hand out an address (yiaddr)")
	}
	if string(bytes.TrimRight(out[108:236], "\x00")) != "snponly.efi" || string(r.options[67]) != "snponly.efi" {
		t.Fatal("boot file missing")
	}
	if r.msgType() != dhcpOffer || string(r.options[60]) != "PXEClient" || len(r.options[97]) != 17 {
		t.Fatalf("options = %v", r.options)
	}
	if !net.IP(r.options[54]).Equal(srv.To4()) {
		t.Fatal("server id")
	}

	ip, _ := parseDHCP(discoverPacket(mac, 7, "iPXE"))
	if !ip.client().IsIPXE {
		t.Fatal("iPXE user class not detected")
	}
	bios, _ := parseDHCP(discoverPacket(mac, 0, ""))
	if bios.client().Platform() != "pcbios" {
		t.Fatal("BIOS arch")
	}
}

func TestTFTPTransfer(t *testing.T) {
	dir := t.TempDir()
	data := make([]byte, 1468*3+100) // several blocks + a short last one
	for i := range data {
		data[i] = byte(i * 7)
	}
	if err := os.WriteFile(filepath.Join(dir, "snponly.efi"), data, 0o644); err != nil {
		t.Fatal(err)
	}
	srv := &TFTP{BindIP: "127.0.0.1", Dir: dir, Allowed: map[string]bool{"snponly.efi": true}}

	cl, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.ParseIP("127.0.0.1")})
	if err != nil {
		t.Fatal(err)
	}
	defer cl.Close()
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	req := []byte("/SNPONLY.EFI\x00octet\x00blksize\x001468\x00tsize\x000\x00")
	go srv.transfer(ctx, cl.LocalAddr().(*net.UDPAddr), req)

	buf := make([]byte, 2000)
	var got []byte
	ack := func(to *net.UDPAddr, blk uint16) {
		a := []byte{0, tftpACK, 0, 0}
		binary.BigEndian.PutUint16(a[2:], blk)
		cl.WriteToUDP(a, to)
	}
	for {
		cl.SetReadDeadline(time.Now().Add(5 * time.Second))
		n, from, err := cl.ReadFromUDP(buf)
		if err != nil {
			t.Fatal(err)
		}
		switch binary.BigEndian.Uint16(buf[:2]) {
		case tftpOACK:
			if !bytes.Contains(buf[:n], []byte("tsize\x00"+strconv.Itoa(len(data)))) {
				t.Fatalf("oack = %q", buf[:n])
			}
			ack(from, 0)
		case tftpDATA:
			blk := binary.BigEndian.Uint16(buf[2:4])
			got = append(got, buf[4:n]...)
			ack(from, blk)
			if n-4 < 1468 {
				if !bytes.Equal(got, data) {
					t.Fatal("data mismatch")
				}
				return
			}
		default:
			t.Fatalf("unexpected packet %q", buf[:n])
		}
	}
}

func TestTFTPRejectsOtherFiles(t *testing.T) {
	srv := &TFTP{BindIP: "127.0.0.1", Dir: t.TempDir(), Allowed: map[string]bool{"snponly.efi": true}}
	cl, _ := net.ListenUDP("udp4", &net.UDPAddr{IP: net.ParseIP("127.0.0.1")})
	defer cl.Close()
	go srv.transfer(context.Background(), cl.LocalAddr().(*net.UDPAddr), []byte("../../windows/win.ini\x00octet\x00"))
	buf := make([]byte, 600)
	cl.SetReadDeadline(time.Now().Add(3 * time.Second))
	n, _, err := cl.ReadFromUDP(buf)
	if err != nil || binary.BigEndian.Uint16(buf[:2]) != tftpERROR {
		t.Fatalf("expected error packet, got %q %v", buf[:n], err)
	}
}

func TestTFTPWindowedFromRoot(t *testing.T) {
	root := t.TempDir()
	os.MkdirAll(filepath.Join(root, "Boot"), 0o755)
	data := make([]byte, 1456*70+3) // more than one window of 16
	for i := range data {
		data[i] = byte(i * 13)
	}
	os.WriteFile(filepath.Join(root, "Boot", "boot.wim"), data, 0o644)
	srv := &TFTP{BindIP: "127.0.0.1", Root: root}
	if srv.resolve(`\Boot\..\..\secret`) != "" || srv.resolve(`C:\Windows\win.ini`) != "" {
		t.Fatal("path escape not refused")
	}
	cl, _ := net.ListenUDP("udp4", &net.UDPAddr{IP: net.ParseIP("127.0.0.1")})
	defer cl.Close()
	go srv.transfer(context.Background(), cl.LocalAddr().(*net.UDPAddr),
		[]byte("\\Boot\\boot.wim\x00octet\x00blksize\x001456\x00windowsize\x0016\x00"))
	buf := make([]byte, 2000)
	var got []byte
	var expect uint16 = 1
	inWindow := 0
	dropped := false
	for {
		cl.SetReadDeadline(time.Now().Add(5 * time.Second))
		n, from, err := cl.ReadFromUDP(buf)
		if err != nil {
			t.Fatal(err)
		}
		op := binary.BigEndian.Uint16(buf[:2])
		if op == tftpOACK {
			cl.WriteToUDP([]byte{0, tftpACK, 0, 0}, from)
			continue
		}
		blk := binary.BigEndian.Uint16(buf[2:4])
		if blk == 20 && !dropped { // simulate one lost packet
			dropped = true
			continue
		}
		if blk != expect {
			continue // out of order after a loss: ignore until resend
		}
		got = append(got, buf[4:n]...)
		expect++
		inWindow++
		last := n-4 < 1456
		if inWindow == 16 || last {
			a := []byte{0, tftpACK, 0, 0}
			binary.BigEndian.PutUint16(a[2:], blk)
			cl.WriteToUDP(a, from)
			inWindow = 0
		}
		if last {
			break
		}
	}
	if !bytes.Equal(got, data) {
		t.Fatalf("data mismatch: %d of %d bytes", len(got), len(data))
	}
}
