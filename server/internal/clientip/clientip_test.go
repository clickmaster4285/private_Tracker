package clientip

import (
	"net/http"
	"net/netip"
	"testing"
)

func req(remote string, xff ...string) *http.Request {
	r, _ := http.NewRequest("GET", "http://x/", nil)
	r.RemoteAddr = remote
	for _, h := range xff {
		r.Header.Add("X-Forwarded-For", h)
	}
	return r
}

func TestFromRequest(t *testing.T) {
	r, err := New("10.9.9.9, 172.16.0.0/24")
	if err != nil {
		t.Fatal(err)
	}
	cases := []struct {
		name string
		req  *http.Request
		want string
	}{
		{"direct caller cannot fake an address", req("192.168.50.7:5123", "10.60.10.21"), "192.168.50.7"},
		{"through the local web server", req("127.0.0.1:4000", "192.168.50.7"), "192.168.50.7"},
		{"caller adds a fake entry in front", req("127.0.0.1:4000", "10.60.10.21, 192.168.50.7"), "192.168.50.7"},
		{"two of our proxies", req("127.0.0.1:4000", "192.168.50.7, 10.9.9.9"), "192.168.50.7"},
		{"fake entry in a separate header", req("127.0.0.1:4000", "10.60.10.21", "192.168.50.7"), "192.168.50.7"},
		{"browser on the server itself", req("127.0.0.1:4000", "127.0.0.1"), "127.0.0.1"},
		{"local, no header", req("[::1]:4000"), "::1"},
		{"ipv4-mapped", req("[::ffff:127.0.0.1]:4000", "::ffff:192.168.50.7"), "192.168.50.7"},
		{"garbage in the chain", req("127.0.0.1:4000", "10.60.10.21, nonsense"), "127.0.0.1"},
	}
	for _, c := range cases {
		if got := r.FromRequest(c.req).String(); got != c.want {
			t.Errorf("%s: got %s, want %s", c.name, got, c.want)
		}
	}
	if r.FromRequest(req("nonsense")).IsValid() {
		t.Error("unreadable peer must be invalid")
	}
}

func TestNetworks(t *testing.T) {
	var nets []netip.Prefix
	for _, s := range []string{"10.60.10.21", "192.168.50.0/24", "fd00::/8"} {
		p, err := ParseNetwork(s)
		if err != nil {
			t.Fatal(s, err)
		}
		nets = append(nets, p)
	}
	for addr, want := range map[string]bool{
		"10.60.10.21": true, "10.60.10.22": false, "192.168.50.200": true, "192.168.51.1": false, "fd12::1": true, "2001::1": false,
	} {
		if got := InAny(netip.MustParseAddr(addr), nets); got != want {
			t.Errorf("%s: %v", addr, got)
		}
	}
	if InAny(netip.Addr{}, nets) {
		t.Error("an unknown address is never inside")
	}
	for _, bad := range []string{"", "10.60.10", "10.60.10.0/33", "pc-12", "0.0.0.0/0x"} {
		if _, err := ParseNetwork(bad); err == nil {
			t.Errorf("%q accepted", bad)
		}
	}
	if p, _ := ParseNetwork("192.168.50.77/24"); p.String() != "192.168.50.0/24" {
		t.Errorf("not masked: %s", p)
	}
}
