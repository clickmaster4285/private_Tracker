package services

import (
	"testing"
	"time"

	"github.com/alpha-ai-tracker/server/internal/dto"
)

func d(s string) time.Time { t, _ := time.Parse("2006-01-02", s); return t }

func TestValidateShiftExtension(t *testing.T) {
	ok := dto.ShiftExtensionInput{EmployeeID: "EMP-1", StartDate: "2026-11-21", AfterMinutes: 15}
	if _, err := validateShiftExtension(ok); err != nil {
		t.Fatalf("valid input rejected: %v", err)
	}
	bad := []dto.ShiftExtensionInput{
		{EmployeeID: "", StartDate: "2026-11-21", AfterMinutes: 15},
		{EmployeeID: "EMP-1", StartDate: "21-11-2026", AfterMinutes: 15},
		{EmployeeID: "EMP-1", StartDate: "2026-11-21"},                                         // 0 minutes
		{EmployeeID: "EMP-1", StartDate: "2026-11-21", AfterMinutes: 800},                      // too long
		{EmployeeID: "EMP-1", StartDate: "2026-11-21", EndDate: "2026-11-20", AfterMinutes: 5}, // backwards
		{EmployeeID: "EMP-1", StartDate: "2026-11-01", EndDate: "2026-12-15", AfterMinutes: 5}, // > 31 days
	}
	for i, in := range bad {
		if _, err := validateShiftExtension(in); err == nil {
			t.Fatalf("case %d accepted: %+v", i, in)
		}
	}
}
