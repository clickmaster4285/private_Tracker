package services

import (
	"bufio"
	"context"
	"fmt"
	"net"
	"net/textproto"
	"net/url"
	"strings"
	"testing"
	"time"
)

func TestCCTVStreamPath(t *testing.T) {
	cases := []struct {
		vendor, stream string
		ch             int
		want           string
	}{
		{"hikvision", "main", 1, "/Streaming/Channels/101"},
		{"hikvision", "sub", 12, "/Streaming/Channels/1202"},
		{"", "main", 3, "/Streaming/Channels/301"}, // unknown style = Hikvision
		{"dahua", "main", 3, "/cam/realmonitor?channel=3&subtype=0"},
		{"dahua", "sub", 3, "/cam/realmonitor?channel=3&subtype=1"},
		{"uniview", "sub", 2, "/unicast/c2/s1/live"},
	}
	for _, c := range cases {
		if got := streamPath(c.vendor, c.ch, c.stream); got != c.want {
			t.Errorf("%s ch%d %s: got %q want %q", c.vendor, c.ch, c.stream, got, c.want)
		}
	}
}

func TestCCTVFixedPort(t *testing.T) {
	if got := hostBaseURL("192.168.88.23"); got != "rtsp://192.168.88.23:554" {
		t.Fatalf("got %q", got)
	}
	if got := hostBaseURL("fe80::1"); got != "rtsp://[fe80::1]:554" {
		t.Fatalf("got %q", got)
	}
}

func TestCCTVMaskURL(t *testing.T) {
	if got := maskURL("rtsp://10.0.0.5:554/Streaming/Channels/101", "admin", true); got != "rtsp://admin:****@10.0.0.5:554/Streaming/Channels/101" {
		t.Fatalf("got %q", got)
	}
	if got := maskURL("rtsp://10.0.0.5:554/x", "", false); got != "rtsp://10.0.0.5:554/x" {
		t.Fatalf("got %q", got)
	}
}

func TestCCTVCleanHost(t *testing.T) {
	for in, want := range map[string]string{"192.168.1.64": "192.168.1.64", " rtsp://nvr.local:554/x ": "nvr.local", "[fe80::1]": "fe80::1"} {
		if got, err := cleanHost(in); err != nil || got != want {
			t.Errorf("%q: got %q %v", in, got, err)
		}
	}
	if _, err := cleanHost("bad host/x"); err == nil {
		t.Error("expected error")
	}
}

// fakeNVR answers RTSP like a recorder that only knows the given path prefix.
func fakeNVR(t *testing.T, knownPrefix string) int {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { ln.Close() })
	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				return
			}
			go func(conn net.Conn) {
				defer conn.Close()
				tp := textproto.NewReader(bufio.NewReader(conn))
				for {
					line, err := tp.ReadLine()
					if err != nil {
						return
					}
					hdr, _ := tp.ReadMIMEHeader()
					f := strings.Fields(line)
					seq := hdr.Get("Cseq")
					if f[0] == "DESCRIBE" {
						u, _ := url.Parse(f[1])
						if strings.HasPrefix(u.Path, knownPrefix) {
							sdp := "v=0\r\nm=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\n"
							fmt.Fprintf(conn, "RTSP/1.0 200 OK\r\nCSeq: %s\r\nContent-Length: %d\r\n\r\n%s", seq, len(sdp), sdp)
							continue
						}
						fmt.Fprintf(conn, "RTSP/1.0 404 Not Found\r\nCSeq: %s\r\n\r\n", seq)
						continue
					}
					fmt.Fprintf(conn, "RTSP/1.0 200 OK\r\nCSeq: %s\r\n\r\n", seq)
				}
			}(conn)
		}
	}()
	return ln.Addr().(*net.TCPAddr).Port
}

func TestCCTVDetectVendor(t *testing.T) {
	s := &CCTVService{cfg: CCTVConfig{ProbeTimeout: 2 * time.Second}}
	defer func(p int) { cctvRTSPPort = p }(cctvRTSPPort)
	for prefix, want := range map[string]string{
		"/Streaming/Channels": "hikvision",
		"/cam/realmonitor":    "dahua",
		"/unicast":            "uniview",
	} {
		cctvRTSPPort = fakeNVR(t, prefix)
		got, res := s.detectVendor(context.Background(), "127.0.0.1", "", "", "")
		if got != want || res.Status != "online" {
			t.Errorf("%s: got %s (%s), want %s", prefix, got, res.Status, want)
		}
	}
	// Unreachable host: keep the stored style, report offline, try only once.
	ln, _ := net.Listen("tcp", "127.0.0.1:0")
	cctvRTSPPort = ln.Addr().(*net.TCPAddr).Port
	ln.Close()
	got, res := s.detectVendor(context.Background(), "127.0.0.1", "", "", "dahua")
	if got != "dahua" || res.Status != "offline" {
		t.Errorf("offline: got %s (%s)", got, res.Status)
	}
}
