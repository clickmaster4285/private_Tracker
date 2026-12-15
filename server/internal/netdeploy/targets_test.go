package netdeploy

import "testing"

func TestParseTargets(t *testing.T) {
	cases := []struct {
		in    string
		count int
		first string
		last  string
	}{
		{"10.60.20.11", 1, "10.60.20.11", "10.60.20.11"},
		{"10.60.20.x", 254, "10.60.20.1", "10.60.20.254"},
		{"10.60.20.*", 254, "10.60.20.1", "10.60.20.254"},
		{"10.60.20.0/24", 254, "10.60.20.1", "10.60.20.254"}, // network + broadcast dropped
		{"10.60.20.10-50", 41, "10.60.20.10", "10.60.20.50"},
		{"10.60.20.250-10.60.21.3", 10, "10.60.20.250", "10.60.21.3"},
		{"192.168.1.5, 192.168.1.5, 192.168.1.6", 2, "192.168.1.5", "192.168.1.6"}, // dedup
		{"10.60.20.5\n10.60.20.7", 2, "10.60.20.5", "10.60.20.7"},
	}
	for _, c := range cases {
		got, err := ParseTargets(c.in)
		if err != nil {
			t.Fatalf("%q: unexpected error %v", c.in, err)
		}
		if len(got) != c.count {
			t.Errorf("%q: count = %d, want %d", c.in, len(got), c.count)
			continue
		}
		if got[0].String() != c.first || got[len(got)-1].String() != c.last {
			t.Errorf("%q: range = %s..%s, want %s..%s", c.in, got[0], got[len(got)-1], c.first, c.last)
		}
	}
}

func TestParseTargetsRejects(t *testing.T) {
	for _, in := range []string{
		"",                    // empty
		"8.8.8.8",             // public address
		"10.60.20.0/8",        // too large
		"example.com",         // not an IP
		"10.60.20.300",        // bad octet
		"10.60.20.x, 1.1.1.1", // one public entry in a list
	} {
		if _, err := ParseTargets(in); err == nil {
			t.Errorf("%q: expected an error, got none", in)
		}
	}
}

func TestVersion3(t *testing.T) {
	cases := map[string]string{"0.0.64.0": "0.0.64", "v0.0.64": "0.0.64", "1.2": "1.2", "": ""}
	for in, want := range cases {
		if got := Version3(in); got != want {
			t.Errorf("Version3(%q) = %q, want %q", in, got, want)
		}
	}
}
