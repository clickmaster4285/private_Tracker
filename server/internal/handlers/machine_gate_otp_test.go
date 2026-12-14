package handlers

import (
	"strings"
	"testing"
)

func TestNewGateOtpCode(t *testing.T) {
	t.Parallel()
	seen := map[string]bool{}
	for i := 0; i < 200; i++ {
		code, err := newGateOtpCode()
		if err != nil {
			t.Fatalf("newGateOtpCode: %v", err)
		}
		if len(code) != gateOtpDigits {
			t.Fatalf("code %q has %d characters, want %d", code, len(code), gateOtpDigits)
		}
		if strings.Trim(code, "0123456789") != "" {
			t.Fatalf("code %q has a character that is not a digit", code)
		}
		if normalizeGateOtpCode(gateOtpDisplay(code)) != code {
			t.Fatalf("the shown form %q does not read back as %q", gateOtpDisplay(code), code)
		}
		seen[code] = true
	}
	// 200 draws from 10^8 values: a repeat here means the generator is not random.
	if len(seen) < 199 {
		t.Fatalf("only %d different codes in 200 draws", len(seen))
	}
}

func TestNormalizeGateOtpCode(t *testing.T) {
	t.Parallel()
	cases := []struct{ in, want string }{
		{"12345678", "12345678"},
		{"1234 5678", "12345678"},
		{" 1234-5678 ", "12345678"},
		{"1 2 3 4 5 6 7 8", "12345678"},
		{"1234567", ""},        // too short
		{"123456789", ""},      // too long
		{"1234567a", ""},       // a letter
		{"1234_5678", ""},      // other separator
		{"", ""},
		{"        ", ""},
		{"１２３４５６７８", ""}, // full-width digits are not accepted
	}
	for _, c := range cases {
		if got := normalizeGateOtpCode(c.in); got != c.want {
			t.Errorf("normalizeGateOtpCode(%q) = %q, want %q", c.in, got, c.want)
		}
	}
}

func TestHashGateOtp(t *testing.T) {
	t.Parallel()
	const pcA = "0f8fad5b-d9cb-469f-a165-70867728950e"
	const pcB = "7c9e6679-7425-40de-944b-e07fc1f90ae7"
	a := hashGateOtp(pcA, "12345678")
	if len(a) != 64 {
		t.Fatalf("hash length %d, want 64 hex characters", len(a))
	}
	if strings.Contains(a, "12345678") {
		t.Fatal("the hash contains the password")
	}
	if a != hashGateOtp(strings.ToUpper(pcA)+" ", "12345678") {
		t.Error("the same PC id in another letter case must give the same hash")
	}
	if a == hashGateOtp(pcB, "12345678") {
		t.Error("the same password on another PC must give another hash")
	}
	if a == hashGateOtp(pcA, "12345679") {
		t.Error("another password must give another hash")
	}
}

func TestGateOtpMinutes(t *testing.T) {
	t.Parallel()
	ip := func(n int) *int { return &n }
	cases := []struct {
		name    string
		in      *int
		want    int
		wantErr bool
	}{
		{"absent = default", nil, gateOtpDefaultMinutes, false},
		{"zero = default", ip(0), gateOtpDefaultMinutes, false},
		{"shortest", ip(5), 5, false},
		{"longest", ip(60), 60, false},
		{"too short", ip(4), 0, true},
		{"too long", ip(61), 0, true},
		{"negative", ip(-10), 0, true},
	}
	for _, c := range cases {
		got, err := gateOtpMinutes(c.in)
		if (err != nil) != c.wantErr || got != c.want {
			t.Errorf("%s: gateOtpMinutes = (%d, %v), want (%d, err=%v)", c.name, got, err, c.want, c.wantErr)
		}
	}
}

func TestGateOtpDisplay(t *testing.T) {
	t.Parallel()
	if got := gateOtpDisplay("12345678"); got != "1234 5678" {
		t.Errorf("gateOtpDisplay = %q, want %q", got, "1234 5678")
	}
	if got := gateOtpDisplay("123"); got != "123" {
		t.Errorf("a code of another length is shown as it is, got %q", got)
	}
}
