package services

import (
	"strings"
	"testing"
	"time"

	"github.com/alpha-ai-tracker/server/internal/repository"
)

func TestOverLimit(t *testing.T) {
	now := time.Date(2026, 12, 15, 12, 0, 0, 0, time.UTC)
	st := func(signedInAgo, activeAgo time.Duration) *repository.WebSessionState {
		return &repository.WebSessionState{CreatedAt: now.Add(-signedInAgo), LastActiveAt: now.Add(-activeAgo)}
	}
	cases := []struct {
		name      string
		st        *repository.WebSessionState
		idle, max time.Duration
		want      string
	}{
		{"in use", st(time.Hour, time.Minute), 30 * time.Minute, 12 * time.Hour, ""},
		{"nobody there", st(time.Hour, 30*time.Minute), 30 * time.Minute, 12 * time.Hour, SessionReasonIdle},
		{"longest session reached while in use", st(12*time.Hour, time.Second), 30 * time.Minute, 12 * time.Hour, SessionReasonExpired},
		{"both off", st(100*time.Hour, 50*time.Hour), 0, 0, ""},
		{"idle off", st(time.Hour, 50*time.Minute), 0, 12 * time.Hour, ""},
		{"max off", st(100*time.Hour, time.Minute), 30 * time.Minute, 0, ""},
	}
	for _, c := range cases {
		if got := overLimit(c.st, c.idle, c.max, now); got != c.want {
			t.Errorf("%s: got %q, want %q", c.name, got, c.want)
		}
	}
}

func TestRecoveryCodes(t *testing.T) {
	shown, hashes, err := newRecoveryCodes("user-1")
	if err != nil || len(shown) != recoveryCodeCount || len(hashes) != recoveryCodeCount {
		t.Fatalf("%v %d %d", err, len(shown), len(hashes))
	}
	seen := map[string]bool{}
	for i, code := range shown {
		if len(code) != 11 || code[5] != '-' || seen[code] {
			t.Fatalf("code %q", code)
		}
		seen[code] = true
		// What a person types back: capitals, spaces, no dash.
		typed := " " + strings.ToUpper(strings.ReplaceAll(code, "-", " ")) + " "
		if hashRecovery("user-1", typed) != hashes[i] {
			t.Fatalf("%q does not match its own hash", typed)
		}
		if hashRecovery("user-2", code) == hashes[i] {
			t.Fatal("a code must belong to one account")
		}
		if strings.Contains(hashes[i], normalizeRecovery(code)) {
			t.Fatal("the hash contains the code")
		}
	}
}

func TestAccountLockedMessage(t *testing.T) {
	msg := (&AccountLockedError{Until: time.Now().Add(14*time.Minute + 30*time.Second)}).Error()
	if !strings.Contains(msg, "15 more minute") {
		t.Fatal(msg)
	}
}
