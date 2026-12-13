package handlers

import "testing"

func TestNormalizeMAC(t *testing.T) {
	got := normalizeMAC("38-a7-46-93-3c-44")
	want := "38:A7:46:93:3C:44"
	if got != want {
		t.Fatalf("normalizeMAC = %q, want %q", got, want)
	}
}

func TestLanIPv4s(t *testing.T) {
	got := lanIPv4s("192.168.50.125,127.0.0.1,::1,192.168.50.125,not-an-ip")
	if len(got) != 1 || got[0] != "192.168.50.125" {
		t.Fatalf("lanIPv4s = %#v, want [192.168.50.125]", got)
	}
}
