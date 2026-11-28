package services

import (
	"errors"
	"testing"
	"time"
)

func seat(t *testing.T, s *ControlRoomService, user string, admin bool) (string, error) {
	t.Helper()
	id, _, err := s.admit(user, user, admin)
	time.Sleep(2 * time.Millisecond) // distinct JoinedAt
	return id, err
}

func TestControlRoomSeats(t *testing.T) {
	s := NewControlRoomService(nil, 2, time.Minute)
	u1, _ := seat(t, s, "u1", false)
	u2, _ := seat(t, s, "u2", false)

	// Two users watching, admin arrives: the longest watcher (u1) is removed.
	if _, err := seat(t, s, "admin", true); err != nil {
		t.Fatalf("admin should get a seat: %v", err)
	}
	var k *ControlRoomKicked
	if _, err := s.Heartbeat(u1, "u1"); !errors.As(err, &k) || k.Reason != KickAdminPriority {
		t.Fatalf("u1 should be kicked for admin priority, got %v", err)
	}
	if _, err := s.Heartbeat(u2, "u2"); err != nil {
		t.Fatalf("u2 should stay: %v", err)
	}

	// Admin + user watching, another user arrives: refused.
	if _, err := seat(t, s, "u3", false); !errors.Is(err, ErrControlRoomFull) {
		t.Fatalf("u3 should be refused, got %v", err)
	}

	// Second admin replaces u2; then a third admin is refused (no non-admin seat to take).
	if _, err := seat(t, s, "admin2", true); err != nil {
		t.Fatal(err)
	}
	if _, err := seat(t, s, "admin3", true); !errors.Is(err, ErrControlRoomFull) {
		t.Fatalf("admin3 should be refused, got %v", err)
	}
}

func TestControlRoomSecondTabReplacesFirst(t *testing.T) {
	s := NewControlRoomService(nil, 2, time.Minute)
	a, _ := seat(t, s, "u1", false)
	b, _ := seat(t, s, "u1", false)
	var k *ControlRoomKicked
	if _, err := s.Heartbeat(a, "u1"); !errors.As(err, &k) || k.Reason != KickOpenedElsewhere {
		t.Fatalf("first tab should be replaced, got %v", err)
	}
	if v, err := s.Heartbeat(b, "u1"); err != nil || len(v) != 1 {
		t.Fatalf("second tab should hold the only seat: %v %d", err, len(v))
	}
}

func TestControlRoomExpiry(t *testing.T) {
	s := NewControlRoomService(nil, 2, 10*time.Millisecond)
	id, _ := seat(t, s, "u1", false)
	time.Sleep(30 * time.Millisecond)
	if got := s.Viewers(); len(got) != 0 {
		t.Fatalf("expected expiry, got %d", len(got))
	}
	var k *ControlRoomKicked
	if _, err := s.Heartbeat(id, "u1"); !errors.As(err, &k) || k.Reason != KickExpired {
		t.Fatalf("expected expired, got %v", err)
	}
}
