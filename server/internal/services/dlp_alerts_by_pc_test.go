package services

import (
	"testing"
	"time"

	"github.com/alpha-ai-tracker/server/internal/repository"
)

func TestGroupAlertsByPC(t *testing.T) {
	t.Parallel()
	at := func(h, m int) time.Time { return time.Date(2026, 12, 14, h, m, 0, 0, time.UTC) }
	rows := []repository.AlertPcUserCount{
		// PC-A: two employees + alerts with nobody signed in
		{PC: "PC-A", EmployeeID: "EMP-1", EmployeeName: "Ali", Total: 5, Open: 2, High: 3, Low: 2, LastAt: at(9, 0)},
		{PC: "PC-A", EmployeeID: "EMP-2", EmployeeName: "Bilal", Total: 7, Open: 7, Critical: 1, Medium: 6, LastAt: at(8, 0)},
		{PC: "pc-a", EmployeeID: "", Total: 1, Open: 1, Critical: 1, LastAt: at(11, 30)}, // same PC, other letter case
		// PC-B: fewer alerts
		{PC: "PC-B", EmployeeID: "EMP-1", EmployeeName: "Ali", Total: 4, Open: 0, Low: 4, LastAt: at(10, 0)},
		// alerts that carry no PC
		{PC: "", EmployeeID: "EMP-3", EmployeeName: "Careem", Total: 4, Open: 1, Medium: 4, LastAt: at(12, 0)},
	}
	got := GroupAlertsByPC(rows)

	if got.Total != 21 {
		t.Errorf("total = %d, want 21", got.Total)
	}
	if len(got.Systems) != 3 {
		t.Fatalf("%d systems, want 3 (PC-A and pc-a are one PC)", len(got.Systems))
	}
	a := got.Systems[0]
	if a.PC != "PC-A" || a.Total != 13 || a.Open != 10 || a.Critical != 2 || a.High != 3 || a.Medium != 6 || a.Low != 2 {
		t.Errorf("busiest system = %+v", a)
	}
	if !a.LastAt.Equal(at(11, 30)) {
		t.Errorf("PC-A newest alert = %v, want 11:30", a.LastAt)
	}
	// employees inside the system: most alerts first
	if len(a.Users) != 3 || a.Users[0].EmployeeID != "EMP-2" || a.Users[1].EmployeeID != "EMP-1" || a.Users[2].EmployeeID != "" {
		t.Errorf("PC-A employees in the wrong order: %+v", a.Users)
	}
	// PC-B and "no PC" both have 4 alerts: the newer alert comes first
	if got.Systems[1].PC != "" || got.Systems[2].PC != "PC-B" {
		t.Errorf("tie on the count must be broken by the newest alert: %q then %q", got.Systems[1].PC, got.Systems[2].PC)
	}
	// every system's numbers are the sum of its employees
	for _, s := range got.Systems {
		sum := 0
		for _, u := range s.Users {
			sum += u.Total
		}
		if sum != s.Total {
			t.Errorf("system %q: employees add up to %d, system says %d", s.PC, sum, s.Total)
		}
	}
}

func TestGroupAlertsByPC_Empty(t *testing.T) {
	t.Parallel()
	got := GroupAlertsByPC(nil)
	if got.Total != 0 || got.Systems == nil || len(got.Systems) != 0 {
		t.Errorf("no alerts must give an empty list (not null): %+v", got)
	}
}
