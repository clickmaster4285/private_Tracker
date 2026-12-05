package handlers

import (
	"strings"
	"testing"
	"time"
)

func TestVersionAtLeast(t *testing.T) {
	t.Parallel()
	cases := []struct {
		v    string
		want bool
	}{
		{"0.0.20.0", true},
		{"0.0.20", true},
		{"v0.0.20", true},
		{" 0.0.21 ", true},
		{"0.0.20-beta", true},
		{"0.1.0", true},
		{"1.0", true},
		{"0.0.19.0", false},
		{"0.0.19", false},
		{"0.0.2", false},
		{"0.0", false},
		{"", false},
		{"abc", false},
		{"0.x.20", false},
	}
	for _, c := range cases {
		if got := versionAtLeast(c.v, trackingStopMinVersion); got != c.want {
			t.Errorf("versionAtLeast(%q, 0.0.20) = %v, want %v", c.v, got, c.want)
		}
	}
}

func TestTrackingStopMinutes(t *testing.T) {
	t.Parallel()
	ip := func(n int) *int { return &n }
	cases := []struct {
		name    string
		in      *int
		want    int
		wantErr bool
	}{
		{"absent = until re-added", nil, 0, false},
		{"zero = until re-added", ip(0), 0, false},
		{"lowest allowed", ip(15), 15, false},
		{"30 minutes", ip(30), 30, false},
		{"24 hours", ip(1440), 1440, false},
		{"too short", ip(14), 0, true},
		{"too long", ip(1441), 0, true},
		{"negative", ip(-30), 0, true},
	}
	for _, c := range cases {
		got, err := trackingStopMinutes(c.in)
		if (err != nil) != c.wantErr || got != c.want {
			t.Errorf("%s: trackingStopMinutes = (%d, %v), want (%d, err=%v)", c.name, got, err, c.want, c.wantErr)
		}
		if err != nil && !strings.Contains(err.Error(), "15 to 1440 minutes") {
			t.Errorf("%s: error should name the allowed range, got %q", c.name, err.Error())
		}
	}
}

func TestTrackingRowActive(t *testing.T) {
	t.Parallel()
	now := time.Date(2026, 12, 4, 17, 0, 0, 0, time.UTC)
	past, future := now.Add(-time.Second), now.Add(time.Second)
	cases := []struct {
		name string
		row  trackingRow
		want bool
	}{
		{"never removed", trackingRow{}, false},
		{"removed, no end", trackingRow{Stopped: true}, true},
		{"removed, end ahead", trackingRow{Stopped: true, Until: &future}, true},
		{"removed, end reached exactly", trackingRow{Stopped: true, Until: &now}, false},
		{"removed, end passed", trackingRow{Stopped: true, Until: &past}, false},
		{"switch off with a stale end", trackingRow{Stopped: false, Until: &future}, false},
	}
	for _, c := range cases {
		if got := c.row.active(now); got != c.want {
			t.Errorf("%s: active = %v, want %v", c.name, got, c.want)
		}
	}
}

func TestDecideTracking(t *testing.T) {
	t.Parallel()
	now := time.Date(2026, 12, 4, 17, 0, 0, 0, time.UTC)
	past, future := now.Add(-time.Minute), now.Add(time.Hour)
	at := func(m int) *time.Time { x := now.Add(time.Duration(m) * time.Minute); return &x }
	cases := []struct {
		name    string
		cur     trackingRow
		stop    bool
		minutes int
		want    trackingChange
	}{
		{"restricted → remove until re-added", trackingRow{}, true, 0,
			trackingChange{Write: true, AlertStopped: true}},
		{"restricted → remove for 30 min", trackingRow{}, true, 30,
			trackingChange{Write: true, Until: at(30), AlertStopped: true}},
		{"removed until re-added → same again (no change)", trackingRow{Stopped: true}, true, 0,
			trackingChange{}},
		{"removed until re-added → now for 1 hour (new end, no alert)", trackingRow{Stopped: true}, true, 60,
			trackingChange{Write: true, Until: at(60), KeepStart: true}},
		{"removed with an end → until re-added (end cleared, no alert)", trackingRow{Stopped: true, Until: &future}, true, 0,
			trackingChange{Write: true, KeepStart: true}},
		{"removed with an end → 2 hours (new end, no alert)", trackingRow{Stopped: true, Until: &future}, true, 120,
			trackingChange{Write: true, Until: at(120), KeepStart: true}},
		{"removal ran out (not swept) → remove again is a new removal", trackingRow{Stopped: true, Until: &past}, true, 30,
			trackingChange{Write: true, Until: at(30), AlertStopped: true}},
		{"removed until re-added → re-add", trackingRow{Stopped: true}, false, 0,
			trackingChange{Write: true, AlertStarted: true}},
		{"removed with an end → re-add", trackingRow{Stopped: true, Until: &future}, false, 0,
			trackingChange{Write: true, AlertStarted: true}},
		{"removal ran out (not swept) → re-add clears it without an alert", trackingRow{Stopped: true, Until: &past}, false, 0,
			trackingChange{Write: true}},
		{"restricted → re-add (no change)", trackingRow{}, false, 0,
			trackingChange{}},
	}
	for _, c := range cases {
		got := decideTracking(c.cur, c.stop, c.minutes, now)
		sameUntil := (got.Until == nil && c.want.Until == nil) ||
			(got.Until != nil && c.want.Until != nil && got.Until.Equal(*c.want.Until))
		if got.Write != c.want.Write || got.KeepStart != c.want.KeepStart || got.AlertStopped != c.want.AlertStopped ||
			got.AlertStarted != c.want.AlertStarted || !sameUntil {
			t.Errorf("%s:\n got  %+v (until %v)\n want %+v (until %v)", c.name, got, got.Until, c.want, c.want.Until)
		}
		if got.AlertStopped && got.AlertStarted {
			t.Errorf("%s: one change never writes two alerts", c.name)
		}
	}
}

func TestTrackingDurationText(t *testing.T) {
	t.Parallel()
	cases := map[int]string{0: "", 15: "15 minutes", 30: "30 minutes", 60: "1 hour", 90: "1 h 30 min",
		120: "2 hours", 240: "4 hours", 480: "8 hours", 1440: "24 hours"}
	for in, want := range cases {
		if got := trackingDurationText(in); got != want {
			t.Errorf("trackingDurationText(%d) = %q, want %q", in, got, want)
		}
	}
}

func TestTrackingNotes(t *testing.T) {
	t.Parallel()
	if got := trackingWho("Fahad", "EMP-10004"); got != "Fahad (EMP-10004)" {
		t.Errorf("trackingWho = %q", got)
	}
	if got := trackingWho("  ", "EMP-10004"); got != "EMP-10004" {
		t.Errorf("trackingWho without a name = %q", got)
	}

	open := trackingStoppedNote("Fahad (EMP-10004)", "Fahad", "EMP-10004", "TEST", "Admin", 0, nil)
	for _, want := range []string{
		"Restrictions removed for Fahad (EMP-10004) on TEST by Admin until an administrator re-adds them.",
		"While Fahad is the one signed in at this PC",
		"Anyone using that Windows session is unrestricted too.",
		"Other employees on this PC stay fully restricted.",
	} {
		if !strings.Contains(open, want) {
			t.Errorf("stopped note %q\n is missing %q", open, want)
		}
	}
	until := time.Date(2026, 12, 4, 17, 30, 0, 0, time.Local)
	timed := trackingStoppedNote("EMP-10004", "", "EMP-10004", "", "Admin", 60, &until)
	for _, want := range []string{"on this PC by Admin for 1 hour (until 4 Dec 17:30", "While EMP-10004 is the one signed in"} {
		if !strings.Contains(timed, want) {
			t.Errorf("timed stopped note %q\n is missing %q", timed, want)
		}
	}
	if len(open) > 1000 || len(timed) > 1000 {
		t.Errorf("notes must fit dlp_alerts.notes as written (≤ 1000 chars): %d / %d", len(open), len(timed))
	}

	if got, want := trackingStartedNote("Fahad (EMP-10004)", "TEST", "Admin"),
		"Restrictions re-added for Fahad (EMP-10004) on TEST by Admin. Blocking and monitoring are back."; got != want {
		t.Errorf("started note = %q, want %q", got, want)
	}
}
