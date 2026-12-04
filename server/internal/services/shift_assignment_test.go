package services

import (
	"testing"
	"time"

	"github.com/alpha-ai-tracker/server/internal/repository"
)

func TestTimesOverlap(t *testing.T) {
	cases := []struct {
		a1, a2, b1, b2 string
		want           bool
	}{
		{"08:00:00", "14:00:00", "14:00:00", "19:00:00", false}, // back to back
		{"08:00:00", "14:00:00", "13:00:00", "19:00:00", true},
		{"19:00:00", "00:00:00", "22:00:00", "06:00:00", true},  // evening vs night
		{"22:00:00", "06:00:00", "05:00:00", "09:00:00", true},  // night spills into morning
		{"22:00:00", "06:00:00", "06:00:00", "14:00:00", false}, // ends when the next starts
	}
	for _, c := range cases {
		if got := timesOverlap(c.a1, c.a2, c.b1, c.b2); got != c.want {
			t.Errorf("timesOverlap(%s-%s, %s-%s) = %v, want %v", c.a1, c.a2, c.b1, c.b2, got, c.want)
		}
	}
}

// Ali: main Morning 08-14, extra Afternoon 14-19, replaces Bilal on Evening 19-00 for one day.
func TestBuildDayShiftsReplacement(t *testing.T) {
	loc := time.UTC
	day := time.Date(2026, 12, 7, 0, 0, 0, 0, loc) // Monday
	d := func(y, m, dd int) time.Time { return time.Date(y, time.Month(m), dd, 0, 0, 0, 0, time.UTC) }
	one := d(2026, 12, 7)
	assigns := []repository.ShiftAssignmentRecord{
		{EmployeeID: "ALI", EmployeeName: "Ali", ShiftID: 2, ShiftName: "Afternoon", StartTime: "14:00:00", EndTime: "19:00:00",
			WorkingDays: "Mon,Tue,Wed,Thu,Fri", Timezone: "UTC", MachineUUID: "pc1", StartDate: d(2026, 12, 1)},
		{EmployeeID: "ALI", EmployeeName: "Ali", ShiftID: 3, ShiftName: "Evening", StartTime: "19:00:00", EndTime: "00:00:00",
			WorkingDays: "Mon,Tue,Wed,Thu,Fri", Timezone: "UTC", MachineUUID: "pc1", StartDate: one, EndDate: &one,
			ReplacesEmployeeID: "BILAL", ReplacesEmployeeName: "Bilal"},
	}
	aliMain := &repository.ScheduleRecord{ShiftID: 1, Name: "Morning", StartTime: "08:00:00", EndTime: "14:00:00", WorkingDays: "Mon,Tue,Wed,Thu,Fri", Timezone: "UTC"}
	ali := buildDayShifts("ALI", day, loc, aliMain, assigns, false)
	if len(ali) != 3 {
		t.Fatalf("Ali: want 3 shifts, got %d", len(ali))
	}
	if ali[0].Kind != "own" || ali[1].Kind != "extra" || ali[2].Kind != "replacement" || ali[2].ReplacesID != "BILAL" {
		t.Fatalf("Ali kinds wrong: %+v", ali)
	}
	for _, s := range ali {
		if !s.Active {
			t.Fatalf("Ali shift %s should be active", s.Name)
		}
	}
	if !ali[2].End.Equal(time.Date(2026, 12, 8, 0, 0, 0, 0, loc)) {
		t.Fatalf("evening should end at midnight, got %v", ali[2].End)
	}

	bilalMain := &repository.ScheduleRecord{ShiftID: 3, Name: "Evening", StartTime: "19:00:00", EndTime: "00:00:00", WorkingDays: "Mon,Tue,Wed,Thu,Fri", Timezone: "UTC"}
	bilal := buildDayShifts("BILAL", day, loc, bilalMain, assigns, false)
	if len(bilal) != 1 || bilal[0].Active || bilal[0].ReplacedByID != "ALI" {
		t.Fatalf("Bilal should be replaced by Ali that day: %+v", bilal)
	}
	next := buildDayShifts("BILAL", day.AddDate(0, 0, 1), loc, bilalMain, assigns, false)
	if len(next) != 1 || !next[0].Active {
		t.Fatalf("Bilal works his own shift the next day: %+v", next)
	}
	if got := buildDayShifts("ALI", day, loc, aliMain, assigns, true); len(got) != 0 {
		t.Fatalf("holiday: want no shifts, got %d", len(got))
	}
}
