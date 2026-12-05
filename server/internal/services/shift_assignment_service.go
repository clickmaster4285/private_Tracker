package services

import (
	"context"
	"errors"
	"fmt"
	"math"
	"sort"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/repository"
)

// More than one shift per employee + shift replacement (2026-12-04).
//
// The main shift stays employees.shift_id. employee_shift_assignments adds extra shifts, each on
// one PC from a start date to an optional end date, on that shift's working days. An extra shift
// may REPLACE another employee assigned to the same PC: that employee is then off that shift on
// those dates (attendance "replaced by …", PC stays locked for them in that slot).

// ─── Per-day shift list ──────────────────────────────────────────────────────────────────────

type dayShift struct {
	Start, End     time.Time
	Name           string
	ShiftID        int
	Kind           string // own | extra | replacement
	Active         bool
	Grace          int
	Machine        string
	MachineUUID    string
	ReplacesID     string
	ReplacesName   string
	ReplacedByID   string
	ReplacedByName string
}

func weekdaySet(workingDays string) map[string]bool {
	out := map[string]bool{}
	for _, raw := range strings.Split(workingDays, ",") {
		k := strings.ToLower(strings.TrimSpace(raw))
		if len(k) >= 3 {
			out[k[:3]] = true
		}
	}
	return out
}

// shiftOn returns the shift window starting on the calendar date (y, m, d) in loc.
func shiftOn(y int, m time.Month, d int, startTime, endTime string, loc *time.Location) (time.Time, time.Time, bool) {
	sc, err1 := time.ParseInLocation("15:04", shortTime(startTime), loc)
	ec, err2 := time.ParseInLocation("15:04", shortTime(endTime), loc)
	if err1 != nil || err2 != nil {
		return time.Time{}, time.Time{}, false
	}
	start := time.Date(y, m, d, sc.Hour(), sc.Minute(), 0, 0, loc)
	end := time.Date(y, m, d, ec.Hour(), ec.Minute(), 0, 0, loc)
	if !end.After(start) {
		end = end.AddDate(0, 0, 1)
	}
	return start, end, true
}

// activeOn: the assignment covers this date (DATE values are compared as calendar dates).
func activeOn(a repository.ShiftAssignmentRecord, y int, m time.Month, d int) bool {
	day := time.Date(y, m, d, 0, 0, 0, 0, time.UTC)
	if day.Before(dateOnly(a.StartDate)) {
		return false
	}
	return a.EndDate == nil || !day.After(dateOnly(*a.EndDate))
}

// buildDayShifts lists every shift of the employee on one work date (dayStart = local midnight
// of the date in loc), active or replaced. Holidays → none.
func buildDayShifts(employeeID string, dayStart time.Time, loc *time.Location,
	main *repository.ScheduleRecord, assigns []repository.ShiftAssignmentRecord, holiday bool) []dayShift {
	if holiday {
		return nil
	}
	y, m, d := dayStart.Date()
	wd := weekdayKey(dayStart.Weekday())

	// coveredBy finds someone else covering (shiftID, machine) of this employee on the date.
	coveredBy := func(shiftID int, machineUUID string) *repository.ShiftAssignmentRecord {
		for i := range assigns {
			a := &assigns[i]
			if a.ReplacesEmployeeID != employeeID || a.EmployeeID == employeeID || a.ShiftID != shiftID {
				continue
			}
			if machineUUID != "" && a.MachineUUID != machineUUID {
				continue
			}
			if activeOn(*a, y, m, d) && weekdaySet(a.WorkingDays)[wd] {
				return a
			}
		}
		return nil
	}

	out := make([]dayShift, 0, 3)
	if main != nil && main.ShiftID > 0 && weekdaySet(main.WorkingDays)[wd] {
		if s, e, ok := shiftOn(y, m, d, main.StartTime, main.EndTime, loc); ok {
			ds := dayShift{Start: s, End: e, Name: main.Name, ShiftID: main.ShiftID, Kind: "own", Active: true, Grace: main.GraceMinutes}
			if c := coveredBy(main.ShiftID, ""); c != nil {
				ds.Active, ds.ReplacedByID, ds.ReplacedByName = false, c.EmployeeID, c.EmployeeName
				ds.Machine = c.MachineName
			}
			out = append(out, ds)
		}
	}
	for _, a := range assigns {
		if a.EmployeeID != employeeID || !activeOn(a, y, m, d) || !weekdaySet(a.WorkingDays)[wd] {
			continue
		}
		aloc, err := time.LoadLocation(a.Timezone)
		if err != nil {
			aloc = loc
		}
		s, e, ok := shiftOn(y, m, d, a.StartTime, a.EndTime, aloc)
		if !ok {
			continue
		}
		ds := dayShift{Start: s, End: e, Name: a.ShiftName, ShiftID: a.ShiftID, Kind: "extra", Active: true,
			Grace: a.GraceMinutes, Machine: a.MachineName, MachineUUID: a.MachineUUID}
		if a.ReplacesEmployeeID != "" {
			ds.Kind, ds.ReplacesID, ds.ReplacesName = "replacement", a.ReplacesEmployeeID, a.ReplacesEmployeeName
		}
		if c := coveredBy(a.ShiftID, a.MachineUUID); c != nil {
			ds.Active, ds.ReplacedByID, ds.ReplacedByName = false, c.EmployeeID, c.EmployeeName
		}
		// The same extra shift is stored once per PC of the employee (POST without machineId);
		// on one date it is ONE shift — keep the first copy, active wins over replaced.
		dup := false
		for i := range out {
			o := &out[i]
			if o.Kind == ds.Kind && o.ShiftID == ds.ShiftID && o.ReplacesID == ds.ReplacesID && o.Start.Equal(ds.Start) {
				dup = true
				if !o.Active && ds.Active {
					*o = ds
				}
				break
			}
		}
		if !dup {
			out = append(out, ds)
		}
	}
	sort.Slice(out, func(i, j int) bool { return out[i].Start.Before(out[j].Start) })
	return out
}

// loadSchedule = the main shift; when the employee has none but holds extra shifts, a schedule
// is made from the first extra shift (no main working days) so the PC and attendance still work.
func (s *TimeAttendanceService) loadSchedule(ctx context.Context, employeeID string) (*repository.ScheduleRecord, error) {
	sched, err := s.repo.GetScheduleForEmployee(ctx, employeeID)
	if err != nil || sched != nil {
		return sched, err
	}
	now := time.Now().UTC()
	assigns, err := s.repo.ListShiftAssignmentsTouching(ctx, employeeID, now.AddDate(0, 0, -31), now.AddDate(1, 0, 0))
	if err != nil {
		return nil, err
	}
	for _, a := range assigns {
		if a.EmployeeID == employeeID {
			return &repository.ScheduleRecord{
				ShiftID: 0, StartTime: a.StartTime, EndTime: a.EndTime, WorkingDays: "",
				Timezone: a.Timezone, GraceMinutes: a.GraceMinutes, ValidFrom: a.StartDate,
			}, nil
		}
	}
	return nil, nil
}

// datedShifts: the active shift windows for yesterday … +8 days (schedule timezone) for the PC.
func (s *TimeAttendanceService) datedShifts(ctx context.Context, employeeID string, sched *repository.ScheduleRecord, loc *time.Location) ([]dto.DatedShift, error) {
	now := time.Now().In(loc)
	today := time.Date(now.Year(), now.Month(), now.Day(), 0, 0, 0, 0, loc)
	from, to := today.AddDate(0, 0, -1), today.AddDate(0, 0, 8)
	assigns, err := s.repo.ListShiftAssignmentsTouching(ctx, employeeID, from, to)
	if err != nil {
		return nil, err
	}
	holidays, err := s.repo.ListHolidays(ctx, from, to)
	if err != nil {
		return nil, err
	}
	isHoliday := map[string]bool{}
	for _, h := range holidays {
		isHoliday[h.Date.Format("2006-01-02")] = true
	}
	// Extra time is baked into the windows (see shift_extension_bake.go).
	grants, err := s.repo.ListShiftExtensions(ctx, employeeID,
		time.Date(from.Year(), from.Month(), from.Day(), 0, 0, 0, 0, time.UTC),
		time.Date(to.Year(), to.Month(), to.Day(), 0, 0, 0, 0, time.UTC))
	if err != nil {
		return nil, err
	}
	out := make([]dto.DatedShift, 0)
	for d := from; !d.After(to); d = d.AddDate(0, 0, 1) {
		key := d.Format("2006-01-02")
		active := make([]dayShift, 0, 3)
		for _, ds := range buildDayShifts(employeeID, d, loc, sched, assigns, isHoliday[key]) {
			if ds.Active {
				active = append(active, ds)
			}
		}
		for _, b := range bakeShiftExtensions(time.Date(d.Year(), d.Month(), d.Day(), 0, 0, 0, 0, time.UTC), active, grants) {
			start, end := b.Start.In(loc), b.End.In(loc)
			out = append(out, dto.DatedShift{
				Date: start.Format("2006-01-02"), Start: start.Format("15:04"), End: end.Format("15:04"),
				ShiftID: b.ShiftID, Name: b.Name, Kind: b.Kind, ReplacesEmployeeID: b.ReplacesID,
				ExtraBeforeMinutes: b.ExtraBefore, ExtraAfterMinutes: b.ExtraAfter,
			})
		}
	}
	return out, nil
}

// attendanceMulti is attendanceForDay for a date that has extra shifts or a replacement.
func attendanceMulti(base dto.AttendanceResponse, days []dayShift, first, last *time.Time,
	presence float64, loc *time.Location) dto.AttendanceResponse {
	r := base
	r.Shifts = make([]dto.AttendanceShift, 0, len(days))
	active := make([]dayShift, 0, len(days))
	replaced := false
	for _, ds := range days {
		r.Shifts = append(r.Shifts, dto.AttendanceShift{
			Name: ds.Name, Start: ds.Start.In(loc).Format("15:04"), End: ds.End.In(loc).Format("15:04"),
			Kind: ds.Kind, Active: ds.Active, Machine: ds.Machine,
			ReplacesEmployeeID: ds.ReplacesID, ReplacesEmployeeName: ds.ReplacesName,
			ReplacedByEmployeeID: ds.ReplacedByID, ReplacedByName: ds.ReplacedByName,
		})
		if ds.Active {
			active = append(active, ds)
		} else {
			replaced = true
		}
	}
	if len(active) == 0 {
		r.Status = "off_shift"
		if replaced {
			r.Status = "replaced"
		}
		r.OffShiftSeconds = int(math.Round(presence))
		r.LateMinutes = 0
		return r
	}
	start, end, required := active[0].Start, active[0].End, 0.0
	for _, ds := range active {
		if ds.End.After(end) {
			end = ds.End
		}
		required += ds.End.Sub(ds.Start).Seconds()
	}
	now := time.Now()
	if first == nil {
		if now.Before(end) {
			r.Status = "unknown"
		} else {
			r.Status = "absent"
		}
		r.LateMinutes = 0
		return r
	}
	lastAt := *first
	if last != nil {
		lastAt = *last
	}
	inShift := 0.0
	for _, ds := range active {
		os, oe := maxTime(*first, ds.Start), minTime(lastAt, ds.End)
		if oe.After(os) {
			inShift += oe.Sub(os).Seconds()
		}
	}
	r.OffShiftSeconds = int(math.Round(math.Max(0, presence-inShift)))
	graceEnd := start.Add(time.Duration(active[0].Grace) * time.Minute)
	switch {
	case !now.Before(end) && inShift < required/2:
		r.Status, r.LateMinutes = "half_day", 0
	case first.After(graceEnd):
		r.Status, r.LateMinutes = "late", int(first.Sub(graceEnd).Minutes())
	default:
		r.Status, r.LateMinutes = "present", 0
	}
	return r
}

// ─── Admin API ────────────────────────────────────────────────────────────────────────────────

func shiftAssignmentResponse(a repository.ShiftAssignmentRecord, asked string) dto.ShiftAssignmentResponse {
	var end *string
	if a.EndDate != nil {
		v := a.EndDate.Format("2006-01-02")
		end = &v
	}
	return dto.ShiftAssignmentResponse{
		ID: a.ID, EmployeeID: a.EmployeeID, EmployeeName: a.EmployeeName,
		ShiftID: a.ShiftID, ShiftName: a.ShiftName,
		StartTime: shortTime(a.StartTime), EndTime: shortTime(a.EndTime), WorkingDays: a.WorkingDays,
		MachineID: a.MachineUUID, MachineName: a.MachineName,
		StartDate: a.StartDate.Format("2006-01-02"), EndDate: end,
		ReplacesEmployeeID: a.ReplacesEmployeeID, ReplacesEmployeeName: a.ReplacesEmployeeName,
		Reason: a.Reason, CreatedBy: a.CreatedBy, CreatedAt: a.CreatedAt,
		Covering: asked != "" && a.EmployeeID != asked,
	}
}

// ListShiftAssignments: the employee's main shift + current and upcoming extra shifts, and the
// shifts others cover for them.
func (s *TimeAttendanceService) ListShiftAssignments(ctx context.Context, employeeID string) (*dto.ShiftAssignmentListResponse, error) {
	employeeID = strings.TrimSpace(employeeID)
	if employeeID == "" {
		return nil, fmt.Errorf("employeeId is required")
	}
	now := time.Now().UTC()
	rows, err := s.repo.ListShiftAssignmentsTouching(ctx, employeeID, now.AddDate(0, 0, -1), now.AddDate(5, 0, 0))
	if err != nil {
		return nil, err
	}
	out := &dto.ShiftAssignmentListResponse{Data: make([]dto.ShiftAssignmentResponse, 0, len(rows))}
	if main, err := s.repo.GetScheduleForEmployee(ctx, employeeID); err == nil && main != nil {
		out.MainShift = &dto.ShiftAssignmentMain{ShiftID: main.ShiftID, ShiftName: main.Name,
			StartTime: shortTime(main.StartTime), EndTime: shortTime(main.EndTime), WorkingDays: main.WorkingDays}
	}
	for _, r := range rows {
		out.Data = append(out.Data, shiftAssignmentResponse(r, employeeID))
	}
	return out, nil
}

// ShiftAssignmentConflict is a rule violation the web shows as is (HTTP 409).
type ShiftAssignmentConflict struct{ Msg string }

func (e *ShiftAssignmentConflict) Error() string { return e.Msg }

func conflictf(format string, a ...any) error {
	return &ShiftAssignmentConflict{Msg: fmt.Sprintf(format, a...)}
}

func datesOverlap(aStart time.Time, aEnd *time.Time, bStart time.Time, bEnd *time.Time) bool {
	if aEnd != nil && dateOnly(*aEnd).Before(dateOnly(bStart)) {
		return false
	}
	if bEnd != nil && dateOnly(*bEnd).Before(dateOnly(aStart)) {
		return false
	}
	return true
}

func shareWorkday(a, b string) bool {
	sa := weekdaySet(a)
	for k := range weekdaySet(b) {
		if sa[k] {
			return true
		}
	}
	return false
}

// clockMinutes: [start, end) in minutes of a day; an overnight shift ends after 1440.
func clockMinutes(startTime, endTime string) (int, int, bool) {
	sc, err1 := time.Parse("15:04", shortTime(startTime))
	ec, err2 := time.Parse("15:04", shortTime(endTime))
	if err1 != nil || err2 != nil {
		return 0, 0, false
	}
	s := sc.Hour()*60 + sc.Minute()
	e := ec.Hour()*60 + ec.Minute()
	if e <= s {
		e += 1440
	}
	return s, e, true
}

// timesOverlap: two daily shifts overlap (also across midnight: 22-06 vs 05-09).
func timesOverlap(aStart, aEnd, bStart, bEnd string) bool {
	as, ae, ok1 := clockMinutes(aStart, aEnd)
	bs, be, ok2 := clockMinutes(bStart, bEnd)
	if !ok1 || !ok2 {
		return false
	}
	for _, off := range []int{-1440, 0, 1440} {
		if as < be+off && bs+off < ae {
			return true
		}
	}
	return false
}

// CreateShiftAssignment checks every rule, stores the extra shift and pokes the PCs.
//
// machineId is optional: empty = the shift applies on EVERY PC the employee is assigned to (an
// employee always works on their own PC(s)); a replacement then uses the employee's PCs the
// replaced employee is also assigned to. Every PC is checked first, then one row per PC is
// stored, and the first row is returned.
func (s *TimeAttendanceService) CreateShiftAssignment(ctx context.Context, in dto.ShiftAssignmentInput, createdBy string) (*dto.ShiftAssignmentResponse, error) {
	emp := strings.TrimSpace(in.EmployeeID)
	machine := strings.TrimSpace(in.MachineID)
	replaces := strings.TrimSpace(in.ReplacesEmployeeID)
	if emp == "" || in.ShiftID <= 0 {
		return nil, fmt.Errorf("employeeId and shiftId are required")
	}
	if replaces == emp {
		return nil, fmt.Errorf("an employee cannot replace themselves")
	}
	start, err := time.Parse("2006-01-02", strings.TrimSpace(in.StartDate))
	if err != nil {
		return nil, fmt.Errorf("startDate must be YYYY-MM-DD")
	}
	var end *time.Time
	if v := strings.TrimSpace(in.EndDate); v != "" {
		e, err := time.Parse("2006-01-02", v)
		if err != nil {
			return nil, fmt.Errorf("endDate must be YYYY-MM-DD")
		}
		if e.Before(start) {
			return nil, fmt.Errorf("endDate must not be before startDate")
		}
		end = &e
	}
	today := dateOnly(time.Now())
	if (end != nil && end.Before(today)) || (end == nil && start.Before(today.AddDate(0, 0, -1))) {
		return nil, fmt.Errorf("the shift must include today or a later date")
	}

	shift, err := s.repo.GetShiftRef(ctx, in.ShiftID)
	if err != nil {
		return nil, err
	}
	if shift == nil {
		return nil, fmt.Errorf("shift not found")
	}

	// Which PCs.
	pcs := []repository.EmployeePC{{MachineUUID: machine}}
	if machine == "" {
		all, err := s.repo.MachinesOfEmployee(ctx, emp)
		if err != nil {
			return nil, err
		}
		if len(all) == 0 {
			return nil, conflictf("This employee is not assigned to any PC yet. Assign them to a PC first (Device Specs → PCs).")
		}
		pcs = all
		if replaces != "" {
			shared := make([]repository.EmployeePC, 0, len(all))
			for _, pc := range all {
				people, err := s.repo.EmployeesOnMachine(ctx, pc.MachineUUID)
				if err != nil {
					return nil, err
				}
				for _, p := range people {
					if p.EmployeeID == replaces {
						shared = append(shared, pc)
						break
					}
				}
			}
			if len(shared) == 0 {
				return nil, conflictf("The employee being replaced does not use any of this employee's PCs — a replacement must be on the same PC.")
			}
			pcs = shared
		}
	}

	// Rules per PC (all PCs are checked before anything is stored).
	for _, pc := range pcs {
		if err := s.checkShiftAssignmentOnPC(ctx, emp, replaces, in.ShiftID, shift, pc.MachineUUID, start, end); err != nil {
			var c *ShiftAssignmentConflict
			if len(pcs) > 1 && pc.Name != "" && errors.As(err, &c) {
				return nil, conflictf("PC %s: %s", pc.Name, c.Msg)
			}
			return nil, err
		}
	}

	// Rule: one employee's shifts never overlap in time.
	if main, err := s.repo.GetScheduleForEmployee(ctx, emp); err == nil && main != nil {
		if shareWorkday(main.WorkingDays, shift.WorkingDays) && timesOverlap(main.StartTime, main.EndTime, shift.StartTime, shift.EndTime) {
			return nil, conflictf("The %s shift (%s–%s) overlaps this employee's main shift %s (%s–%s).",
				shift.Name, shortTime(shift.StartTime), shortTime(shift.EndTime), main.Name, shortTime(main.StartTime), shortTime(main.EndTime))
		}
	}
	far := start.AddDate(5, 0, 0)
	if end != nil {
		far = *end
	}
	mine, err := s.repo.ListShiftAssignmentsTouching(ctx, emp, start, far)
	if err != nil {
		return nil, err
	}
	for _, a := range mine {
		if a.EmployeeID != emp || !datesOverlap(start, end, a.StartDate, a.EndDate) {
			continue
		}
		if shareWorkday(a.WorkingDays, shift.WorkingDays) && timesOverlap(a.StartTime, a.EndTime, shift.StartTime, shift.EndTime) {
			return nil, conflictf("The %s shift overlaps this employee's %s shift (%s–%s) on PC %s.",
				shift.Name, a.ShiftName, shortTime(a.StartTime), shortTime(a.EndTime), a.MachineName)
		}
	}

	ids := make([]string, 0, len(pcs))
	for _, pc := range pcs {
		id, err := s.repo.CreateShiftAssignment(ctx, repository.NewShiftAssignment{
			EmployeeID: emp, ShiftID: in.ShiftID, MachineUUID: pc.MachineUUID, StartDate: start, EndDate: end,
			ReplacesEmployeeID: replaces, Reason: strings.TrimSpace(in.Reason), CreatedBy: createdBy,
		})
		if err != nil {
			for _, done := range ids { // best effort: never leave half of a multi-PC grant behind
				_, _ = s.repo.DeleteShiftAssignment(ctx, done)
			}
			return nil, err
		}
		ids = append(ids, id)
	}
	s.notifyChanged()
	rec, err := s.repo.GetShiftAssignment(ctx, ids[0])
	if err != nil || rec == nil {
		return &dto.ShiftAssignmentResponse{ID: ids[0]}, err
	}
	resp := shiftAssignmentResponse(*rec, emp)
	return &resp, nil
}

// checkShiftAssignmentOnPC applies the per-PC rules of an extra shift on one PC.
func (s *TimeAttendanceService) checkShiftAssignmentOnPC(ctx context.Context, emp, replaces string, shiftID int,
	shift *repository.ShiftRef, machine string, start time.Time, end *time.Time) error {
	// Rule: the employee (and the replaced employee) must be assigned to this PC.
	people, err := s.repo.EmployeesOnMachine(ctx, machine)
	if err != nil {
		return err
	}
	var me, them *repository.MachinePerson
	for i := range people {
		switch people[i].EmployeeID {
		case emp:
			me = &people[i]
		case replaces:
			them = &people[i]
		}
	}
	if me == nil {
		return conflictf("This employee is not assigned to that PC. Assign them to the PC first (Device Specs → PCs), or pick one of their PCs.")
	}
	onPC, err := s.repo.ListShiftAssignmentsOnMachine(ctx, machine, start, end)
	if err != nil {
		return err
	}

	// Rule: a replacement covers a shift the replaced employee really has on this same PC.
	if replaces != "" {
		if them == nil {
			return conflictf("The employee being replaced is not assigned to this PC — a replacement must be on the same PC.")
		}
		has := them.MainShiftID == shiftID
		for _, a := range onPC {
			if a.EmployeeID == replaces && a.ShiftID == shiftID {
				has = true
			}
			if a.ReplacesEmployeeID == replaces && a.ShiftID == shiftID && a.EmployeeID != emp {
				return conflictf("%s is already being replaced on the %s shift by %s on those dates.", them.Name, shift.Name, a.EmployeeName)
			}
		}
		if !has {
			return conflictf("%s does not have the %s shift on this PC, so it cannot be covered.", them.Name, shift.Name)
		}
	}

	// Rule: the same shift is never held by two employees on the same PC on the same dates.
	if me.MainShiftID == shiftID {
		return conflictf("%s is already this employee's main shift.", shift.Name)
	}
	for _, p := range people {
		if p.EmployeeID != emp && p.EmployeeID != replaces && p.MainShiftID == shiftID {
			return conflictf("%s already has the %s shift on this PC. To cover for %s, choose \"Replacing %s\".", p.Name, shift.Name, p.Name, p.Name)
		}
	}
	for _, a := range onPC {
		if a.ShiftID != shiftID || !datesOverlap(start, end, a.StartDate, a.EndDate) {
			continue
		}
		if a.EmployeeID == emp {
			return conflictf("This employee already has the %s shift on this PC on those dates.", shift.Name)
		}
		if a.EmployeeID == replaces || (replaces != "" && a.ReplacesEmployeeID == replaces) {
			continue
		}
		return conflictf("%s already has the %s shift on this PC on those dates.", a.EmployeeName, shift.Name)
	}
	return nil
}

func (s *TimeAttendanceService) DeleteShiftAssignment(ctx context.Context, id string) (bool, error) {
	ok, err := s.repo.DeleteShiftAssignment(ctx, strings.TrimSpace(id))
	if err == nil && ok {
		s.notifyChanged()
	}
	return ok, err
}
