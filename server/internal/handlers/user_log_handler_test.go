package handlers

import (
	"reflect"
	"strings"
	"testing"
	"time"
)

func TestParseUserLogKinds(t *testing.T) {
	t.Parallel()
	all := []string{"session", "app", "web", "file", "alert", "face", "lock"}
	cases := []struct {
		in      string
		want    []string
		wantErr bool
	}{
		{"", all, false},
		{"  ", all, false},
		{",", all, false},
		{"web", []string{"web"}, false},
		{"web,app", []string{"app", "web"}, false}, // always the fixed order
		{" Alert , FACE ", []string{"alert", "face"}, false},
		{"app,app", []string{"app"}, false},
		{"app,keys", nil, true},
		{"'; DROP TABLE users; --", nil, true},
	}
	for _, c := range cases {
		got, err := parseUserLogKinds(c.in)
		if (err != nil) != c.wantErr || !reflect.DeepEqual(got, c.want) {
			t.Errorf("parseUserLogKinds(%q) = (%v, %v), want (%v, err=%v)", c.in, got, err, c.want, c.wantErr)
		}
	}
}

func TestBuildUserLogSQL(t *testing.T) {
	t.Parallel()
	one := buildUserLogSQL([]string{"alert"})
	if strings.Contains(one, "UNION ALL") {
		t.Error("one kind must not be merged with anything")
	}
	if !strings.Contains(one, "FROM dlp_alerts") || strings.Contains(one, "FROM app_sessions") {
		t.Error("the alert query must read dlp_alerts only")
	}
	all := buildUserLogSQL(userLogKinds)
	if n := strings.Count(all, "UNION ALL"); n != len(userLogKinds)-1 {
		t.Errorf("%d UNION ALL for %d kinds", n, len(userLogKinds))
	}
	// Every branch pages by itself (its own cursor test + limit) and reads one employee only.
	if n := strings.Count(all, "LIMIT $8"); n != len(userLogKinds)+1 {
		t.Errorf("LIMIT $8 appears %d times, want %d (one per kind + the merge)", n, len(userLogKinds)+1)
	}
	if n := strings.Count(all, "= ANY($9::text[])"); n != len(userLogKinds) {
		t.Errorf("PC filter appears %d times, want %d", n, len(userLogKinds))
	}
	if n := strings.Count(all, "employee_id = $1"); n != len(userLogKinds) {
		t.Errorf("employee filter appears %d times, want %d", n, len(userLogKinds))
	}
	for _, k := range userLogKinds {
		if _, ok := userLogBranchSQL[k]; !ok {
			t.Errorf("kind %q has no query", k)
		}
	}
	if len(userLogBranchSQL) != len(userLogKinds) {
		t.Errorf("%d queries for %d kinds", len(userLogBranchSQL), len(userLogKinds))
	}
}

func TestUserLogCursorRoundTrip(t *testing.T) {
	t.Parallel()
	at := time.Date(2026, 12, 14, 9, 30, 15, 123456000, time.FixedZone("PKT", 5*3600))
	in := userLogCursor{At: at, Kind: "web", ID: "a|b|c"} // an id may contain the separator
	out, err := decodeUserLogCursor(encodeUserLogCursor(in))
	if err != nil || out == nil {
		t.Fatalf("decode: %v", err)
	}
	if !out.At.Equal(at) || out.Kind != in.Kind || out.ID != in.ID {
		t.Errorf("round trip = %+v, want %+v", *out, in)
	}
	if c, err := decodeUserLogCursor(""); c != nil || err != nil {
		t.Errorf("empty cursor = (%v, %v), want first page", c, err)
	}
	for _, bad := range []string{"%%%", "aGVsbG8", encodeUserLogCursor(userLogCursor{At: at, Kind: "keys", ID: "1"}),
		encodeUserLogCursor(userLogCursor{At: at, Kind: "web", ID: ""})} {
		if c, err := decodeUserLogCursor(bad); err == nil {
			t.Errorf("decodeUserLogCursor(%q) = %+v, want an error", bad, c)
		}
	}
}

func TestParseUserLogTime(t *testing.T) {
	t.Parallel()
	if got, err := parseUserLogTime("", false); got != nil || err != nil {
		t.Errorf("empty = (%v, %v), want no limit", got, err)
	}
	got, err := parseUserLogTime("2026-12-14T09:00:00+05:00", false)
	if err != nil || !got.Equal(time.Date(2026, 12, 14, 4, 0, 0, 0, time.UTC)) {
		t.Errorf("instant = (%v, %v)", got, err)
	}
	from, _ := parseUserLogTime("2026-12-14", false)
	to, _ := parseUserLogTime("2026-12-14", true)
	if !from.Equal(time.Date(2026, 12, 14, 0, 0, 0, 0, time.UTC)) || !to.Equal(time.Date(2026, 12, 15, 0, 0, 0, 0, time.UTC)) {
		t.Errorf("a plain date must cover the whole day: from %v to %v", from, to)
	}
	if _, err := parseUserLogTime("yesterday", false); err == nil {
		t.Error("\"yesterday\" must be refused")
	}
}

func TestUserLogSearchPattern(t *testing.T) {
	t.Parallel()
	if userLogSearchPattern("   ") != nil {
		t.Error("blank search must mean no search")
	}
	if got := *userLogSearchPattern(" chrome "); got != "%chrome%" {
		t.Errorf("pattern = %q", got)
	}
	if got := *userLogSearchPattern(`50%_a\b`); got != `%50\%\_a\\b%` {
		t.Errorf("wildcards must be taken literally, got %q", got)
	}
	if got := *userLogSearchPattern(strings.Repeat("x", 500)); len(got) != 102 {
		t.Errorf("long search is cut to 100 characters, pattern length %d", len(got))
	}
}

func TestParseUserLogMachines(t *testing.T) {
	if ids, err := parseUserLogMachines(""); err != nil || ids != nil {
		t.Errorf("empty: %v %v", ids, err)
	}
	if ids, err := parseUserLogMachines(" a , b ,,"); err != nil || len(ids) != 2 || ids[1] != "b" {
		t.Errorf("list: %v %v", ids, err)
	}
	if _, err := parseUserLogMachines(strings.Repeat("x,", 21)); err == nil {
		t.Error("more than 20 ids must fail")
	}
}
