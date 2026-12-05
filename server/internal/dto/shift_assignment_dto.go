package dto

import "time"

// ShiftAssignmentInput — POST /shift-assignments: give an employee an extra shift on a PC,
// optionally covering (replacing) another employee assigned to the same PC.
type ShiftAssignmentInput struct {
	EmployeeID         string `json:"employeeId"`
	ShiftID            int    `json:"shiftId"`
	MachineID          string `json:"machineId"`          // optional: empty = every PC the employee is assigned to
	StartDate          string `json:"startDate"`          // YYYY-MM-DD
	EndDate            string `json:"endDate"`            // YYYY-MM-DD, empty = ongoing
	ReplacesEmployeeID string `json:"replacesEmployeeId"` // optional
	Reason             string `json:"reason"`
}

type ShiftAssignmentResponse struct {
	ID                   string    `json:"id"`
	EmployeeID           string    `json:"employeeId"`
	EmployeeName         string    `json:"employeeName"`
	ShiftID              int       `json:"shiftId"`
	ShiftName            string    `json:"shiftName"`
	StartTime            string    `json:"startTime"` // HH:MM
	EndTime              string    `json:"endTime"`
	WorkingDays          string    `json:"workingDays"`
	MachineID            string    `json:"machineId"`
	MachineName          string    `json:"machineName"`
	StartDate            string    `json:"startDate"`
	EndDate              *string   `json:"endDate"`
	ReplacesEmployeeID   string    `json:"replacesEmployeeId,omitempty"`
	ReplacesEmployeeName string    `json:"replacesEmployeeName,omitempty"`
	Reason               string    `json:"reason"`
	CreatedBy            string    `json:"createdBy"`
	CreatedAt            time.Time `json:"createdAt"`
	// Covering is true when this row was returned because the asked employee is the one being
	// replaced (somebody else works their shift).
	Covering bool `json:"covering"`
}

type ShiftAssignmentListResponse struct {
	// Main shift of the employee (employees.shift_id), when any.
	MainShift *ShiftAssignmentMain      `json:"mainShift"`
	Data      []ShiftAssignmentResponse `json:"data"`
}

type ShiftAssignmentMain struct {
	ShiftID     int    `json:"shiftId"`
	ShiftName   string `json:"shiftName"`
	StartTime   string `json:"startTime"`
	EndTime     string `json:"endTime"`
	WorkingDays string `json:"workingDays"`
}

// DatedShift is one shift window on one work date in /schedules/me (yesterday … +8 days).
// Start/End are HH:MM in the schedule timezone; End <= Start means it ends the next day.
type DatedShift struct {
	Date               string `json:"date"`
	Start              string `json:"start"`
	End                string `json:"end"`
	ShiftID            int    `json:"shiftId"`
	Name               string `json:"name"`
	Kind               string `json:"kind"` // own | extra | replacement
	ReplacesEmployeeID string `json:"replacesEmployeeId,omitempty"`
	// Extra time already applied to Start / End (cumulative grants attached to this shift).
	ExtraBeforeMinutes int `json:"extraBeforeMinutes"`
	ExtraAfterMinutes  int `json:"extraAfterMinutes"`
}

// AttendanceShift is one shift on an attendance day (only sent when the day has extra shifts
// or a replacement).
type AttendanceShift struct {
	Name                 string `json:"name"`
	Start                string `json:"start"` // HH:MM
	End                  string `json:"end"`
	Kind                 string `json:"kind"` // own | extra | replacement
	Active               bool   `json:"active"`
	Machine              string `json:"machine,omitempty"`
	ReplacesEmployeeID   string `json:"replacesEmployeeId,omitempty"`
	ReplacesEmployeeName string `json:"replacesEmployeeName,omitempty"`
	ReplacedByEmployeeID string `json:"replacedByEmployeeId,omitempty"`
	ReplacedByName       string `json:"replacedByName,omitempty"`
}
