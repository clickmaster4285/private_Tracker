package services

import (
	"time"

	"github.com/alpha-ai-tracker/server/internal/repository"
)

// Extra time belongs to a shift (migration 106, 2026-12-05).
//
// Example (owner): shiftA 09:00–10:00 (main), shiftB 10:00–11:00.
//   - +10 then +10 while the employee only has A → both attach to A → A ends 10:20 (they ADD UP).
//   - A is then also given B → A 09:00–10:20 and B 10:00–11:00 touch → the PC sees one window
//     until 11:00 (the earlier +20 stay on A, absorbed by the merge).
//   - +30 given now (inside the A+B block) attaches to B, the block's last shift → 11:30.
//
// The server bakes the minutes into the dated shift windows of GET /schedules/me, so PCs never
// add them a second time (the response's "extensions" list is empty when datedShifts=true).

// maxShiftWindow keeps one extended window below a full day (a 24 h window has no end on a clock).
const maxShiftWindow = 23*time.Hour + 59*time.Minute

// extensionAttachment picks the shifts a grant given at `now` belongs to.
//
// shifts are the employee's ACTIVE shifts on the grant's start date. When that date is today
// (isToday) the shifts are grouped into blocks of touching/overlapping shifts and the block that
// contains now is used, else the latest block that has already ended, else the first upcoming
// block. On another date the whole day is one choice. after = the block's shift that ends last,
// before = the block's shift that starts first. 0 = none (stored as NULL).
func extensionAttachment(shifts []dayShift, now time.Time, isToday bool) (beforeShiftID, afterShiftID int) {
	if len(shifts) == 0 {
		return 0, 0
	}
	sorted := sortedByStart(shifts)
	pick := sorted
	if isToday {
		blocks := shiftBlocks(sorted)
		var chosen []dayShift
		for _, b := range blocks { // block containing now
			s, e := blockSpan(b)
			if !now.Before(s) && now.Before(e) {
				chosen = b
				break
			}
		}
		if chosen == nil { // latest block that already ended
			for _, b := range blocks {
				if _, e := blockSpan(b); !e.After(now) {
					chosen = b
				}
			}
		}
		if chosen == nil { // first upcoming block
			for _, b := range blocks {
				if s, _ := blockSpan(b); s.After(now) {
					chosen = b
					break
				}
			}
		}
		if chosen == nil {
			chosen = blocks[len(blocks)-1]
		}
		pick = chosen
	}
	first, last := pick[0], pick[0]
	for _, ds := range pick[1:] {
		if ds.Start.Before(first.Start) {
			first = ds
		}
		if ds.End.After(last.End) {
			last = ds
		}
	}
	return first.ShiftID, last.ShiftID
}

func sortedByStart(shifts []dayShift) []dayShift {
	out := append([]dayShift(nil), shifts...)
	for i := 1; i < len(out); i++ {
		for j := i; j > 0 && out[j].Start.Before(out[j-1].Start); j-- {
			out[j], out[j-1] = out[j-1], out[j]
		}
	}
	return out
}

// shiftBlocks groups start-sorted shifts: a shift that starts at or before the running end of the
// current block joins it (back-to-back shifts are one block).
func shiftBlocks(sorted []dayShift) [][]dayShift {
	blocks := make([][]dayShift, 0, len(sorted))
	var cur []dayShift
	var curEnd time.Time
	for _, ds := range sorted {
		if cur != nil && !ds.Start.After(curEnd) {
			cur = append(cur, ds)
			if ds.End.After(curEnd) {
				curEnd = ds.End
			}
			continue
		}
		if cur != nil {
			blocks = append(blocks, cur)
		}
		cur, curEnd = []dayShift{ds}, ds.End
	}
	if cur != nil {
		blocks = append(blocks, cur)
	}
	return blocks
}

func blockSpan(b []dayShift) (time.Time, time.Time) {
	s, e := b[0].Start, b[0].End
	for _, ds := range b[1:] {
		if ds.Start.Before(s) {
			s = ds.Start
		}
		if ds.End.After(e) {
			e = ds.End
		}
	}
	return s, e
}

// bakedShift is an active shift window with the day's extra time already applied.
type bakedShift struct {
	dayShift
	ExtraBefore int
	ExtraAfter  int
}

// bakeShiftExtensions applies every grant covering workDate (calendar date; any location) to the
// day's ACTIVE shifts. Each grant's after-minutes go to the shift it was attached to
// (AfterShiftID) when that shift is active that day, else to the day's latest-ending shift;
// before-minutes likewise to the earliest-starting shift. Minutes ADD UP per shift and side,
// capped at maxExtensionMinutes, and a window never reaches 24 h.
func bakeShiftExtensions(workDate time.Time, shifts []dayShift, grants []repository.ShiftExtensionRecord) []bakedShift {
	out := make([]bakedShift, len(shifts))
	for i, ds := range shifts {
		out[i] = bakedShift{dayShift: ds}
	}
	if len(shifts) == 0 {
		return out
	}
	day := dateOnly(workDate)
	earliest, latest := 0, 0
	for i, ds := range shifts {
		if ds.Start.Before(shifts[earliest].Start) {
			earliest = i
		}
		if ds.End.After(shifts[latest].End) {
			latest = i
		}
	}
	target := func(id *int, fallback int) int {
		if id != nil && *id > 0 {
			for i, ds := range shifts {
				if ds.ShiftID == *id {
					return i
				}
			}
		}
		return fallback
	}
	for _, g := range grants {
		if day.Before(dateOnly(g.StartDate)) || day.After(dateOnly(g.EndDate)) {
			continue
		}
		if g.AfterMinutes > 0 {
			out[target(g.AfterShiftID, latest)].ExtraAfter += g.AfterMinutes
		}
		if g.BeforeMinutes > 0 {
			out[target(g.BeforeShiftID, earliest)].ExtraBefore += g.BeforeMinutes
		}
	}
	for i := range out {
		b := &out[i]
		if b.ExtraBefore > maxExtensionMinutes {
			b.ExtraBefore = maxExtensionMinutes
		}
		if b.ExtraAfter > maxExtensionMinutes {
			b.ExtraAfter = maxExtensionMinutes
		}
		b.Start = b.Start.Add(-time.Duration(b.ExtraBefore) * time.Minute)
		b.End = b.End.Add(time.Duration(b.ExtraAfter) * time.Minute)
		if b.End.Sub(b.Start) > maxShiftWindow {
			b.End = b.Start.Add(maxShiftWindow)
		}
	}
	return out
}
