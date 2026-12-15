package netdeploy

import (
	"encoding/binary"
	"strings"
	"testing"
)

func nbName(name string, suffix byte, group bool) []byte {
	b := []byte(name + strings.Repeat(" ", 15-len(name)))
	b = append(b, suffix)
	var flags uint16 = 0x0400
	if group {
		flags |= 0x8000
	}
	return binary.BigEndian.AppendUint16(b, flags)
}

func TestParseNBStat(t *testing.T) {
	req := nbstatRequest(0x1234)
	if len(req) != 50 {
		t.Fatalf("request length %d, want 50", len(req))
	}
	// Reply = header + echoed question name + type/class/ttl/rdlength + table + MAC.
	p := append([]byte{}, req[:12]...)
	p = append(p, req[12:46]...)
	p = append(p, 0, 0x21, 0, 1, 0, 0, 0, 0, 0, 0)
	p = append(p, 4)
	p = append(p, nbName("CAU-PC-07", 0x00, false)...)
	p = append(p, nbName("CUSTOMS", 0x00, true)...)
	p = append(p, nbName("CAU-PC-07", 0x20, false)...)
	p = append(p, nbName("AHMED", 0x03, false)...)
	p = append(p, 0x00, 0x1a, 0x2b, 0x3c, 0x4d, 0x5e)

	info, err := parseNBStat(p)
	if err != nil {
		t.Fatal(err)
	}
	if info.Name != "CAU-PC-07" || info.Workgroup != "CUSTOMS" || info.User != "AHMED" || info.MAC != "00-1A-2B-3C-4D-5E" {
		t.Fatalf("got %+v", info)
	}
	if _, err := parseNBStat(p[:20]); err == nil {
		t.Fatal("short reply should fail")
	}
}

func TestParseARP(t *testing.T) {
	win := `
Interface: 10.60.20.5 --- 0x7
  Internet Address      Physical Address      Type
  10.60.20.1            00-11-22-33-44-55     dynamic
  10.60.20.255          ff-ff-ff-ff-ff-ff     static
  224.0.0.22            01-00-5e-00-00-16     static`
	m := parseARP(win)
	if m["10.60.20.1"] != "00-11-22-33-44-55" || len(m) != 1 {
		t.Fatalf("windows arp: %v", m)
	}
	lin := `? (192.168.1.9) at aa:bb:cc:dd:ee:ff [ether] on eth0`
	if parseARP(lin)["192.168.1.9"] != "AA-BB-CC-DD-EE-FF" {
		t.Fatal("linux arp")
	}
}

func TestQualifyUser(t *testing.T) {
	cases := map[[2]string]string{
		{"admin", "PC1"}:       `PC1\admin`,
		{`DOM\admin`, "PC1"}:   `DOM\admin`,
		{"a@dom.local", "PC1"}: "a@dom.local",
		{"admin", ""}:          "admin",
	}
	for in, want := range cases {
		if got := qualifyUser(in[0], in[1]); got != want {
			t.Errorf("qualifyUser(%q,%q)=%q want %q", in[0], in[1], got, want)
		}
	}
}

func TestParseNeighbors(t *testing.T) {
	m := parseNeighbors("10.60.10.207 38-A7-46-93-3B-F5\r\n10.60.10.9 00-00-00-00-00-00\r\n192.168.1.4 dev eth0 lladdr aa:bb:cc:00:11:22 REACHABLE\n")
	if m["10.60.10.207"] != "38-A7-46-93-3B-F5" || m["192.168.1.4"] != "AA-BB-CC-00-11-22" || len(m) != 2 {
		t.Fatalf("got %v", m)
	}
}
