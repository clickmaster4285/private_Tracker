package services

import "testing"

func TestCCTVStreamPath(t *testing.T) {
	cases := []struct {
		vendor, tpl, stream string
		ch                  int
		want                string
	}{
		{"hikvision", "", "main", 1, "/Streaming/Channels/101"},
		{"hikvision", "", "sub", 12, "/Streaming/Channels/1202"},
		{"dahua", "", "main", 3, "/cam/realmonitor?channel=3&subtype=0"},
		{"dahua", "", "sub", 3, "/cam/realmonitor?channel=3&subtype=1"},
		{"uniview", "", "sub", 2, "/unicast/c2/s1/live"},
		{"generic", "live/ch{channel2}_{subtype}", "main", 4, "/live/ch04_0"},
		{"generic", "/{stream}/{channel}/{streamno}", "sub", 7, "/sub/7/2"},
	}
	for _, c := range cases {
		if got := streamPath(c.vendor, c.tpl, c.ch, c.stream); got != c.want {
			t.Errorf("%s ch%d %s: got %q want %q", c.vendor, c.ch, c.stream, got, c.want)
		}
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
