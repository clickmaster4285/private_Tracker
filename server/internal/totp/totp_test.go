package totp

import (
	"encoding/base32"
	"strings"
	"testing"
	"time"
)

// RFC 6238 appendix B (SHA-1, secret "12345678901234567890"), truncated to 6 digits.
func TestRFC6238Vectors(t *testing.T) {
	secret := base32.StdEncoding.WithPadding(base32.NoPadding).EncodeToString([]byte("12345678901234567890"))
	for unix, want := range map[int64]string{
		59: "287082", 1111111109: "081804", 1111111111: "050471", 1234567890: "005924", 2000000000: "279037", 20000000000: "353130",
	} {
		got, err := CodeAt(secret, Step(time.Unix(unix, 0)))
		if err != nil || got != want {
			t.Fatalf("t=%d: got %s (%v), want %s", unix, got, err, want)
		}
	}
}

func TestVerifyWindowAndReplay(t *testing.T) {
	secret, err := NewSecret()
	if err != nil || len(secret) != 32 {
		t.Fatalf("secret %q %v", secret, err)
	}
	now := time.Unix(1_800_000_000, 0)
	code, _ := CodeAt(secret, Step(now))

	step, ok := Verify(secret, " "+code[:3]+" "+code[3:], now, 1, 0)
	if !ok || step != Step(now) {
		t.Fatal("the current code must be accepted (spaces ignored)")
	}
	if _, ok := Verify(secret, code, now, 1, step); ok {
		t.Fatal("a code that was already used must be refused")
	}
	if _, ok := Verify(secret, code, now.Add(30*time.Second), 1, 0); !ok {
		t.Fatal("one step late is inside the window")
	}
	if _, ok := Verify(secret, code, now.Add(90*time.Second), 1, 0); ok {
		t.Fatal("three steps late is outside the window")
	}
	for _, bad := range []string{"", "12345", "1234567", "abcdef"} {
		if _, ok := Verify(secret, bad, now, 1, 0); ok {
			t.Fatalf("%q accepted", bad)
		}
	}
	if _, ok := Verify("not base32 !", code, now, 1, 0); ok {
		t.Fatal("bad secret accepted")
	}
	u := URL("Alpha Console", "a b@x.pk", secret)
	if !strings.HasPrefix(u, "otpauth://totp/Alpha%20Console:a%20b@x.pk?") || !strings.Contains(u, "secret="+secret) {
		t.Fatalf("url %s", u)
	}
}
