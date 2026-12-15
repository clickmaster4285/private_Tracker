package handlers

import (
	"fmt"
	"strings"
	"testing"
	"time"
)

func TestPlaceLabel(t *testing.T) {
	t.Parallel()
	cases := []struct{ seat, room, floor, officer, host, want string }{
		{"12", "702", "7", "Ali Khan", "CAU-92E617", "Seat 12, Room 702, Floor 7 — Ali Khan (CAU-92E617)"},
		{"12", "", "7", "", "CAU-92E617", "Seat 12, Floor 7 (CAU-92E617)"},
		{"", "", "", "Ali Khan", "CAU-92E617", "Ali Khan's PC (CAU-92E617)"},
		{"", "", "", "", "CAU-92E617", "PC CAU-92E617"},
		{"", "", "", "", "", "PC unknown PC"},
	}
	for _, c := range cases {
		if got := PlaceLabel(c.seat, c.room, c.floor, c.officer, c.host); got != c.want {
			t.Errorf("PlaceLabel = %q, want %q", got, c.want)
		}
	}
}

func TestPlanDisconnectAlerts(t *testing.T) {
	t.Parallel()
	now := time.Date(2026, 12, 14, 13, 0, 0, 0, time.Local)
	ago := func(s int) time.Time { return now.Add(-time.Duration(s) * time.Second) }
	gb := func(s int) *time.Time { v := ago(s); return &v }
	yes, no := true, false
	pc := func(id string, quiet int) presencePC {
		return presencePC{UUID: id, MachineID: "m-" + id, Hostname: "CAU-" + id, Fast: true, LastSeen: ago(quiet), IPs: "10.60." + id + ".5"}
	}
	one := func(t *testing.T, pcs []presencePC, up *bool) presenceAlert {
		t.Helper()
		got := PlanDisconnectAlerts(pcs, now, func(presencePC) *bool { return up })
		if len(got) != 1 {
			t.Fatalf("%d alerts, want 1: %+v", len(got), got)
		}
		return got[0]
	}

	t.Run("nothing before 60 s; alert at 60 s", func(t *testing.T) {
		if got := PlanDisconnectAlerts([]presencePC{pc("1", 59)}, now, nil); len(got) != 0 {
			t.Fatalf("alert after 59 s: %+v", got)
		}
		a := one(t, []presencePC{pc("1", 61)}, &no)
		if a.Severity != "high" || a.Reason != "no_last_message" {
			t.Errorf("got %s / %s", a.Severity, a.Reason)
		}
	})
	t.Run("an older build keeps 3 minutes", func(t *testing.T) {
		p := pc("1", 120)
		p.Fast = false
		if got := PlanDisconnectAlerts([]presencePC{p}, now, nil); len(got) != 0 {
			t.Fatalf("old build alerted after 2 min")
		}
		p.LastSeen = ago(181)
		one(t, []presencePC{p}, nil)
	})
	t.Run("clean shutdown is low and says so", func(t *testing.T) {
		p := pc("1", 70)
		p.GoodbyeAt, p.GoodbyeReason = gb(71), "shutdown"
		a := one(t, []presencePC{p}, nil)
		if a.Severity != "low" || a.Reason != "shutdown" || !strings.Contains(a.Notes, "Not a security event") {
			t.Errorf("%+v", a)
		}
	})
	t.Run("an old goodbye does not explain today's silence", func(t *testing.T) {
		p := pc("1", 70)
		p.GoodbyeAt, p.GoodbyeReason = gb(9000), "shutdown"
		if a := one(t, []presencePC{p}, &no); a.Reason != "no_last_message" {
			t.Errorf("reason %s", a.Reason)
		}
	})
	t.Run("service stopped = critical", func(t *testing.T) {
		p := pc("1", 70)
		p.GoodbyeAt, p.GoodbyeReason = gb(70), "service_stop"
		if a := one(t, []presencePC{p}, nil); a.Severity != "critical" || a.Reason != "agent_stopped" {
			t.Errorf("%+v", a)
		}
	})
	t.Run("PC answers ping but agent silent = agent killed, critical", func(t *testing.T) {
		if a := one(t, []presencePC{pc("1", 70)}, &yes); a.Severity != "critical" || a.Reason != "agent_silent" {
			t.Errorf("%+v", a)
		}
	})
	t.Run("a PC already covered by an alert is left alone", func(t *testing.T) {
		p := pc("1", 500)
		p.Covered = true
		if got := PlanDisconnectAlerts([]presencePC{p}, now, nil); len(got) != 0 {
			t.Fatalf("%+v", got)
		}
	})
	t.Run("a whole room dropping = ONE alert, even when some are only 45 s quiet", func(t *testing.T) {
		var pcs []presencePC
		for i := 0; i < 20; i++ {
			p := pc(fmt.Sprint(100+i), 45+i) // 45 … 64 s: only a few are past 60 s yet
			p.Room, p.Floor, p.Seat = "702", "7", fmt.Sprint(i+1)
			pcs = append(pcs, p)
		}
		other := pc("9", 5) // a PC elsewhere, fine
		a := one(t, append(pcs, other), &no)
		if a.Type != "machines_disconnected_group" || len(a.PCs) != 20 {
			t.Fatalf("type %s, %d PCs", a.Type, len(a.PCs))
		}
		if !strings.Contains(a.Notes, "20 of 20 PCs in Room 702, Floor 7") {
			t.Errorf("notes: %s", a.Notes)
		}
	})
	t.Run("two of ten in a room are two separate alerts", func(t *testing.T) {
		var pcs []presencePC
		for i := 0; i < 10; i++ {
			q := 5
			if i < 2 {
				q = 90
			}
			p := pc(fmt.Sprint(200+i), q)
			p.Room = "101"
			pcs = append(pcs, p)
		}
		if got := PlanDisconnectAlerts(pcs, now, nil); len(got) != 2 || got[0].Type != "machine_disconnected" {
			t.Fatalf("%d alerts: %+v", len(got), got)
		}
	})
	t.Run("without room / floor the same network is the area", func(t *testing.T) {
		var pcs []presencePC
		for i := 0; i < 4; i++ {
			p := pc("7", 80)
			p.UUID, p.IPs = fmt.Sprint("n", i), fmt.Sprintf("10.60.30.%d", 10+i)
			pcs = append(pcs, p)
		}
		a := one(t, pcs, nil)
		if a.Type != "machines_disconnected_group" || !strings.Contains(a.Notes, "network 10.60.30.x") {
			t.Errorf("%+v", a)
		}
	})
	t.Run("PCs shut down normally do not make an area alert", func(t *testing.T) {
		var pcs []presencePC
		for i := 0; i < 4; i++ {
			p := pc(fmt.Sprint(300+i), 80)
			p.Room, p.GoodbyeAt, p.GoodbyeReason = "5", gb(80), "shutdown"
			pcs = append(pcs, p)
		}
		got := PlanDisconnectAlerts(pcs, now, nil)
		if len(got) != 4 || got[0].Severity != "low" {
			t.Fatalf("%d alerts, first %+v", len(got), got[0])
		}
	})
}

func TestLocalClock(t *testing.T) {
	t.Parallel()
	now := time.Date(2026, 12, 14, 13, 0, 0, 0, time.Local)
	if got := localClock(now.Add(-time.Minute), now); got != "12:59:00" {
		t.Errorf("today: %q", got)
	}
	if got := localClock(now.AddDate(0, 0, -2), now); got != "12 Dec 13:00" {
		t.Errorf("other day: %q", got)
	}
}
