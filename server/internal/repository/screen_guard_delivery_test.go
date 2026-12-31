package repository

import (
	"testing"
	"time"
)

func TestLockDelivery(t *testing.T) {
	now := time.Date(2026, 12, 31, 12, 0, 0, 0, time.UTC)
	at := func(d time.Duration) *time.Time { v := now.Add(-d); return &v }
	for name, tc := range map[string]struct {
		lock ScreenGuardLock
		want string
	}{
		"still locked":                   {ScreenGuardLock{LastPollAt: at(2 * time.Second)}, "locked"},
		"pc confirmed":                   {ScreenGuardLock{UnlockedAt: at(9 * time.Second), DeliveredAt: at(5 * time.Second), AppliedAt: at(4 * time.Second)}, "applied"},
		"pc received, older pc":          {ScreenGuardLock{UnlockedAt: at(9 * time.Second), DeliveredAt: at(5 * time.Second)}, "delivered"},
		"unlocked, pc asking":            {ScreenGuardLock{UnlockedAt: at(2 * time.Second), LastPollAt: at(4 * time.Second)}, "sending"},
		"unlocked, service in contact":   {ScreenGuardLock{UnlockedAt: at(2 * time.Second), LastPollAt: at(time.Hour), PcLastSeen: at(10 * time.Second)}, "sending"},
		"unlocked, pc silent":            {ScreenGuardLock{UnlockedAt: at(2 * time.Second), LastPollAt: at(5 * time.Minute), PcLastSeen: at(5 * time.Minute)}, "waiting_pc"},
		"unlocked, pc never heard of":    {ScreenGuardLock{UnlockedAt: at(2 * time.Second)}, "waiting_pc"},
		"unlocked, exactly at the limit": {ScreenGuardLock{UnlockedAt: at(time.Second), LastPollAt: at(LockPcFresh)}, "sending"},
	} {
		if got := LockDelivery(&tc.lock, now); got != tc.want {
			t.Errorf("%s: got %q, want %q", name, got, tc.want)
		}
	}
}
