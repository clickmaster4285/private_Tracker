package services

import (
	"context"
	"fmt"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/repository"
)

const (
	maxExtensionMinutes   = 720 // 12 h either side
	maxExtensionRangeDays = 31
)

// SetChangeNotifier attaches the presence-socket push sent after an extension is granted or
// removed, so the employee's PC re-pulls its shift (and Windows sign-in hours) right away.
func (s *TimeAttendanceService) SetChangeNotifier(fn func() int) { s.changeNotifier = fn }

func (s *TimeAttendanceService) notifyChanged() {
	if s.changeNotifier != nil {
		s.changeNotifier()
	}
}

// ListShiftExtensions returns an employee's grants from yesterday onwards (current + upcoming).
func (s *TimeAttendanceService) ListShiftExtensions(ctx context.Context, employeeID string) (*dto.ShiftExtensionListResponse, error) {
	employeeID = strings.TrimSpace(employeeID)
	if employeeID == "" {
		return nil, fmt.Errorf("employeeId is required")
	}
	from := time.Now().UTC().AddDate(0, 0, -1)
	rows, err := s.repo.ListShiftExtensions(ctx, employeeID, from, from.AddDate(5, 0, 0))
	if err != nil {
		return nil, err
	}
	out := &dto.ShiftExtensionListResponse{Data: make([]dto.ShiftExtensionResponse, 0, len(rows))}
	for _, r := range rows {
		out.Data = append(out.Data, shiftExtensionResponse(r))
	}
	return out, nil
}

// CreateShiftExtension validates and stores a grant, then pokes the PCs.
func (s *TimeAttendanceService) CreateShiftExtension(ctx context.Context, in dto.ShiftExtensionInput, createdBy string) (*dto.ShiftExtensionResponse, error) {
	rec, err := validateShiftExtension(in)
	if err != nil {
		return nil, err
	}
	rec.CreatedBy = createdBy
	before, after, moveTo, err := s.resolveExtensionAttachment(ctx, rec.EmployeeID, rec.StartDate, time.Now())
	if err != nil {
		return nil, err
	}
	if moveTo != nil {
		// Granted today while the employee is inside an overnight shift that started yesterday:
		// the minutes belong to that shift, whose work date is yesterday.
		if rec.EndDate.Equal(rec.StartDate) {
			rec.EndDate = *moveTo
		}
		rec.StartDate = *moveTo
	}
	if before > 0 && rec.BeforeMinutes > 0 {
		rec.BeforeShiftID = &before
	}
	if after > 0 && rec.AfterMinutes > 0 {
		rec.AfterShiftID = &after
	}
	created, err := s.repo.CreateShiftExtension(ctx, *rec)
	if err != nil {
		return nil, err
	}
	s.notifyChanged()
	resp := shiftExtensionResponse(*created)
	return &resp, nil
}

// DeleteShiftExtension removes a grant; false when it did not exist.
func (s *TimeAttendanceService) DeleteShiftExtension(ctx context.Context, id int64) (bool, error) {
	employeeID, err := s.repo.DeleteShiftExtension(ctx, id)
	if err != nil || employeeID == "" {
		return false, err
	}
	s.notifyChanged()
	return true, nil
}

func validateShiftExtension(in dto.ShiftExtensionInput) (*repository.ShiftExtensionRecord, error) {
	employeeID := strings.TrimSpace(in.EmployeeID)
	if employeeID == "" {
		return nil, fmt.Errorf("employeeId is required")
	}
	start, err := time.Parse("2006-01-02", strings.TrimSpace(in.StartDate))
	if err != nil {
		return nil, fmt.Errorf("startDate must be YYYY-MM-DD")
	}
	end := start
	if strings.TrimSpace(in.EndDate) != "" {
		if end, err = time.Parse("2006-01-02", strings.TrimSpace(in.EndDate)); err != nil {
			return nil, fmt.Errorf("endDate must be YYYY-MM-DD")
		}
	}
	if end.Before(start) {
		return nil, fmt.Errorf("endDate must not be before startDate")
	}
	if end.Sub(start) > time.Duration(maxExtensionRangeDays-1)*24*time.Hour {
		return nil, fmt.Errorf("extra time can cover at most %d days", maxExtensionRangeDays)
	}
	if in.BeforeMinutes < 0 || in.AfterMinutes < 0 ||
		in.BeforeMinutes > maxExtensionMinutes || in.AfterMinutes > maxExtensionMinutes {
		return nil, fmt.Errorf("minutes must be between 0 and %d", maxExtensionMinutes)
	}
	if in.BeforeMinutes+in.AfterMinutes == 0 {
		return nil, fmt.Errorf("give at least 1 minute before the start or after the end")
	}
	return &repository.ShiftExtensionRecord{
		EmployeeID:    employeeID,
		StartDate:     start,
		EndDate:       end,
		BeforeMinutes: in.BeforeMinutes,
		AfterMinutes:  in.AfterMinutes,
		Reason:        strings.TrimSpace(in.Reason),
	}, nil
}

// resolveExtensionAttachment finds the shifts a grant starting on startDate belongs to (see
// extensionAttachment): the employee's ACTIVE shifts that date (main + extra, minus replaced,
// none on a holiday), in the schedule's timezone. 0 = none.
//
// When startDate is today and the employee is right now inside an overnight shift that started
// YESTERDAY (and no shift of today contains now), the grant belongs to that running shift:
// moveTo = yesterday's date (UTC calendar date) so the minutes are baked on its work date.
func (s *TimeAttendanceService) resolveExtensionAttachment(ctx context.Context, employeeID string, startDate, now time.Time) (int, int, *time.Time, error) {
	sched, err := s.loadSchedule(ctx, employeeID)
	if err != nil || sched == nil {
		return 0, 0, nil, err
	}
	loc, err := time.LoadLocation(sched.Timezone)
	if err != nil {
		loc = time.UTC
	}
	activeOn := func(date time.Time) ([]dayShift, error) {
		dayStart := time.Date(date.Year(), date.Month(), date.Day(), 0, 0, 0, 0, loc)
		assigns, err := s.repo.ListShiftAssignmentsTouching(ctx, employeeID, dayStart.AddDate(0, 0, -1), dayStart.AddDate(0, 0, 1))
		if err != nil {
			return nil, err
		}
		dayUTC := time.Date(date.Year(), date.Month(), date.Day(), 0, 0, 0, 0, time.UTC)
		holidays, err := s.repo.ListHolidays(ctx, dayUTC, dayUTC)
		if err != nil {
			return nil, err
		}
		active := make([]dayShift, 0, 3)
		for _, ds := range buildDayShifts(employeeID, dayStart, loc, sched, assigns, len(holidays) > 0) {
			if ds.Active {
				active = append(active, ds)
			}
		}
		return active, nil
	}
	active, err := activeOn(startDate)
	if err != nil {
		return 0, 0, nil, err
	}
	local := now.In(loc)
	isToday := local.Year() == startDate.Year() && local.Month() == startDate.Month() && local.Day() == startDate.Day()
	if isToday && !anyContains(active, now) {
		yesterday := dateOnly(startDate).AddDate(0, 0, -1)
		prev, err := activeOn(yesterday)
		if err != nil {
			return 0, 0, nil, err
		}
		if anyContains(prev, now) {
			before, after := extensionAttachment(prev, now, true)
			return before, after, &yesterday, nil
		}
	}
	before, after := extensionAttachment(active, now, isToday)
	return before, after, nil, nil
}

func anyContains(shifts []dayShift, now time.Time) bool {
	for _, ds := range shifts {
		if !now.Before(ds.Start) && now.Before(ds.End) {
			return true
		}
	}
	return false
}

func dateOnly(t time.Time) time.Time {
	return time.Date(t.Year(), t.Month(), t.Day(), 0, 0, 0, 0, time.UTC)
}

func shiftExtensionResponse(r repository.ShiftExtensionRecord) dto.ShiftExtensionResponse {
	return dto.ShiftExtensionResponse{
		ID:            r.ID,
		EmployeeID:    r.EmployeeID,
		StartDate:     r.StartDate.Format("2006-01-02"),
		EndDate:       r.EndDate.Format("2006-01-02"),
		BeforeMinutes: r.BeforeMinutes,
		AfterMinutes:  r.AfterMinutes,
		Reason:        r.Reason,
		CreatedBy:     r.CreatedBy,
		CreatedAt:     r.CreatedAt,

		BeforeShiftName: r.BeforeShiftName,
		AfterShiftName:  r.AfterShiftName,
	}
}
