package services

import (
	"testing"
	"time"

	"github.com/alpha-ai-tracker/server/internal/repository"
)

// Owner example: shiftA 09:00–10:00 (id 1, main), shiftB 10:00–11:00 (id 2).
var bakeDay = time.Date(2026, 12, 7, 0, 0, 0, 0, time.UTC)

func at(h, m int) time.Time {
	return bakeDay.Add(time.Duration(h)*time.Hour + time.Duration(m)*time.Minute)
}

func shiftA() dayShift {
	return dayShift{Start: at(9, 0), End: at(10, 0), Name: "A", ShiftID: 1, Kind: "own", Active: true}
}
func shiftB() dayShift {
	return dayShift{Start: at(10, 0), End: at(11, 0), Name: "B", ShiftID: 2, Kind: "extra", Active: true}
}

func intp(v int) *int { return &v }

func grant(before, after int, beforeID, afterID *int) repository.ShiftExtensionRecord {
	return repository.ShiftExtensionRecord{StartDate: bakeDay, EndDate: bakeDay,
		BeforeMinutes: before, AfterMinutes: after, BeforeShiftID: beforeID, AfterShiftID: afterID}
}

// mergedEnd = end of the merged (touching/overlapping) window that starts with the first shift.
func mergedEnd(b []bakedShift) time.Time {
	ds := make([]dayShift, len(b))
	for i := range b {
		ds[i] = b[i].dayShift
	}
	blocks := shiftBlocks(sortedByStart(ds))
	_, e := blockSpan(blocks[0])
	return e
}

func TestExtensionAttachment_OwnerExample(t *testing.T) {
	// Only A: +10 at 09:55 and +10 at 10:05 (A just ended) both go to A.
	for _, now := range []time.Time{at(9, 55), at(10, 5)} {
		if b, a := extensionAttachment([]dayShift{shiftA()}, now, true); a != 1 || b != 1 {
			t.Fatalf("now %v: attach = (%d,%d), want A", now, b, a)
		}
	}
	// A and B (one block 09–11): a grant at 10:30 goes after B, before A.
	if b, a := extensionAttachment([]dayShift{shiftB(), shiftA()}, at(10, 30), true); a != 2 || b != 1 {
		t.Fatalf("block attach = (%d,%d), want before A, after B", b, a)
	}
	// Separate blocks: A 09–10, NIGHT 22–23 (id 3). At 15:00 the latest ended block is A.
	night := dayShift{Start: at(22, 0), End: at(23, 0), ShiftID: 3, Active: true}
	if _, a := extensionAttachment([]dayShift{shiftA(), night}, at(15, 0), true); a != 1 {
		t.Fatalf("after-ended attach = %d, want A", a)
	}
	// Before anything started today: first upcoming block.
	if _, a := extensionAttachment([]dayShift{shiftA(), night}, at(7, 0), true); a != 1 {
		t.Fatalf("upcoming attach = %d, want A", a)
	}
	// Another day: whole day, latest end / earliest start.
	if b, a := extensionAttachment([]dayShift{shiftA(), night}, at(7, 0), false); a != 3 || b != 1 {
		t.Fatalf("other-day attach = (%d,%d), want before A, after NIGHT", b, a)
	}
	if b, a := extensionAttachment(nil, at(7, 0), true); a != 0 || b != 0 {
		t.Fatal("no shift must attach nowhere")
	}
}

func TestBakeShiftExtensions_OwnerExample(t *testing.T) {
	g1 := grant(0, 10, nil, intp(1))
	g2 := grant(0, 10, nil, intp(1))

	// 1) +10 +10 on A → ends 10:20 (cumulative, not max).
	got := bakeShiftExtensions(bakeDay, []dayShift{shiftA()}, []repository.ShiftExtensionRecord{g1, g2})
	if !got[0].End.Equal(at(10, 20)) || got[0].ExtraAfter != 20 {
		t.Fatalf("A end = %v (+%d), want 10:20", got[0].End, got[0].ExtraAfter)
	}

	// 2) A also gets B → A 09–10:20, B 10–11 → merged until 11:00; the +20 stays on A.
	got = bakeShiftExtensions(bakeDay, []dayShift{shiftA(), shiftB()}, []repository.ShiftExtensionRecord{g1, g2})
	if got[0].ExtraAfter != 20 || got[1].ExtraAfter != 0 {
		t.Fatalf("extra A=%d B=%d, want 20/0", got[0].ExtraAfter, got[1].ExtraAfter)
	}
	if e := mergedEnd(got); !e.Equal(at(11, 0)) {
		t.Fatalf("merged end = %v, want 11:00", e)
	}

	// 3) +30 given afterwards attaches to B → 11:30.
	g3 := grant(0, 30, nil, intp(2))
	got = bakeShiftExtensions(bakeDay, []dayShift{shiftA(), shiftB()}, []repository.ShiftExtensionRecord{g1, g2, g3})
	if !got[1].End.Equal(at(11, 30)) || got[1].ExtraAfter != 30 || got[0].ExtraAfter != 20 {
		t.Fatalf("after +30: A+%d B end %v +%d", got[0].ExtraAfter, got[1].End, got[1].ExtraAfter)
	}
	if e := mergedEnd(got); !e.Equal(at(11, 30)) {
		t.Fatalf("merged end = %v, want 11:30", e)
	}
}

func TestBakeShiftExtensions_FallbacksAndCaps(t *testing.T) {
	// NULL attachment (older grant) → latest-ending / earliest-starting shift.
	got := bakeShiftExtensions(bakeDay, []dayShift{shiftA(), shiftB()},
		[]repository.ShiftExtensionRecord{grant(15, 5, nil, nil)})
	if got[0].ExtraBefore != 15 || got[1].ExtraAfter != 5 || !got[0].Start.Equal(at(8, 45)) {
		t.Fatalf("fallback: %+v", got)
	}
	// Attached shift not active that day → fallback.
	got = bakeShiftExtensions(bakeDay, []dayShift{shiftA()}, []repository.ShiftExtensionRecord{grant(0, 5, nil, intp(9))})
	if got[0].ExtraAfter != 5 {
		t.Fatalf("missing target: %+v", got[0])
	}
	// Grant on another date is ignored.
	other := grant(0, 30, nil, intp(1))
	other.StartDate, other.EndDate = bakeDay.AddDate(0, 0, 1), bakeDay.AddDate(0, 0, 1)
	got = bakeShiftExtensions(bakeDay, []dayShift{shiftA()}, []repository.ShiftExtensionRecord{other})
	if got[0].ExtraAfter != 0 {
		t.Fatal("grant of another date applied")
	}
	// Cap 720 per side and never a 24 h window.
	big := []repository.ShiftExtensionRecord{grant(700, 700, nil, nil), grant(700, 700, nil, nil)}
	got = bakeShiftExtensions(bakeDay, []dayShift{shiftA()}, big)
	if got[0].ExtraAfter != 720 || got[0].ExtraBefore != 720 {
		t.Fatalf("cap: %+v", got[0])
	}
	if got[0].End.Sub(got[0].Start) != maxShiftWindow {
		t.Fatalf("window = %v, want %v", got[0].End.Sub(got[0].Start), maxShiftWindow)
	}
	if len(bakeShiftExtensions(bakeDay, nil, big)) != 0 {
		t.Fatal("no shifts must bake nothing")
	}
}

// The same extra shift stored on two PCs is one shift on the day.
func TestBuildDayShiftsDedupPerPC(t *testing.T) {
	start := time.Date(2026, 12, 1, 0, 0, 0, 0, time.UTC)
	mk := func(pc string) repository.ShiftAssignmentRecord {
		return repository.ShiftAssignmentRecord{EmployeeID: "ALI", ShiftID: 2, ShiftName: "B", StartTime: "10:00:00",
			EndTime: "11:00:00", WorkingDays: "Mon,Tue,Wed,Thu,Fri", Timezone: "UTC", MachineUUID: pc, StartDate: start}
	}
	got := buildDayShifts("ALI", bakeDay, time.UTC, nil, []repository.ShiftAssignmentRecord{mk("pc1"), mk("pc2")}, false)
	if len(got) != 1 {
		t.Fatalf("shifts = %d, want 1", len(got))
	}
}
