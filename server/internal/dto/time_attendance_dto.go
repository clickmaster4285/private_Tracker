package dto

import "time"

type HolidayResponse struct {
	ID     int    `json:"id"`
	Date   string `json:"date"`
	Label  string `json:"label"`
	Status string `json:"status"` // pending | approved | rejected
}

type HolidayInput struct {
	Date   string `json:"date"`
	Label  string `json:"label"`
	Status string `json:"status"` // pending | approved | rejected; empty → pending on create
}

type ScheduleResponse struct {
	ID            string            `json:"id"`
	Timezone      string            `json:"timezone"`
	GraceMinutes  int               `json:"graceMinutes"`
	WeeklyPattern map[string]string `json:"weeklyPattern"`
	Holidays      []HolidayResponse `json:"holidays"`
	ValidFrom     string            `json:"validFrom"`
	ValidTo       *string           `json:"validTo"`
	// Extra time granted to this employee per work date ("Give extra time").
	Extensions []ShiftExtensionDay `json:"extensions"`
	// Every shift window per work date (main shift minus replaced dates, plus extra and
	// replacement shifts). DatedShifts=true tells new PCs to use Shifts instead of
	// WeeklyPattern; older PCs ignore both fields and keep using the main shift.
	DatedShifts bool         `json:"datedShifts"`
	Shifts      []DatedShift `json:"shifts"`
}

type AttendanceResponse struct {
	EmployeeID      string     `json:"employeeId"`
	WorkDate        string     `json:"workDate"`
	Timezone        string     `json:"timezone"`
	FirstActiveAt   *time.Time `json:"firstActiveAt"`
	LastActiveAt    *time.Time `json:"lastActiveAt"`
	ActiveSeconds   int        `json:"activeSeconds"`
	IdleSeconds     int        `json:"idleSeconds"`
	OffShiftSeconds int        `json:"offShiftSeconds"`
	Status          string     `json:"status"`
	LateMinutes     int        `json:"lateMinutes"`
	// ArrivalSource: "face_verified" when FirstActiveAt is the first successful face
	// verification of the work window, "activity" when it is the first activity event.
	ArrivalSource     string     `json:"arrivalSource,omitempty"`
	VerifiedArrivalAt *time.Time `json:"verifiedArrivalAt,omitempty"`
	// Shifts of the day when it has extra shifts or a replacement (status "replaced" = every
	// shift of the day was covered by someone else).
	Shifts []AttendanceShift `json:"shifts,omitempty"`
}

type AttendanceRangeResponse struct {
	Data       []AttendanceResponse `json:"data"`
	Total      int                  `json:"total"`
	Page       int                  `json:"page"`
	PerPage    int                  `json:"perPage"`
	TotalPages int                  `json:"totalPages"`
}

// DaySessionEventsResponse is the JWT list of session_events for one work day.
type DaySessionEventsResponse struct {
	EmployeeID string                 `json:"employeeId"`
	WorkDate   string                 `json:"workDate"`
	Timezone   string                 `json:"timezone"`
	Data       []SessionEventResponse `json:"data"`
	Total      int                    `json:"total"`
}
