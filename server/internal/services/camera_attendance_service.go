package services

import (
	"context"
	"errors"
	"fmt"
	"log"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"time"

	"github.com/google/uuid"

	"github.com/alpha-ai-tracker/server/internal/config"
	"github.com/alpha-ai-tracker/server/internal/repository"
)

// CameraAttendancePermission is the RBAC submodule key of the Camera Attendance page.
const CameraAttendancePermission = "camera-attendance"

// Camera gate reasons returned to the PC.
const (
	CameraGateDisabled = "disabled"   // CAMERA_ATTENDANCE_GATE_ENABLED=false — internet open
	CameraGateSeen     = "seen"       // seen by a camera in this shift — internet open
	CameraGateNotSeen  = "not_seen"   // not seen yet in this shift — server only
	CameraGateNoFace   = "no_face"    // no enrolled face — server only (cannot ever be seen)
	CameraGateNoShift  = "no_shift"   // no shift assigned — server only
)

var (
	ErrCameraAttendanceNotFound = errors.New("not found")
	ErrCameraAttendanceInvalid  = errors.New("invalid detection")
)

// CameraGateStatus answers "may this employee's PC use the internet now?".
type CameraGateStatus struct {
	Required    bool       `json:"required"`
	Allowed     bool       `json:"allowed"`
	Reason      string     `json:"reason"`
	EmployeeID  string     `json:"employeeId"`
	WorkDate    string     `json:"workDate,omitempty"`
	WindowStart *time.Time `json:"windowStart,omitempty"`
	WindowEnd   *time.Time `json:"windowEnd,omitempty"`
	SeenAt      *time.Time `json:"seenAt,omitempty"`
	CameraName  string     `json:"cameraName,omitempty"`
	ServerTime  time.Time  `json:"serverTime"`
}

// CameraDetectionInput is one detection reported by the camera_worker.
type CameraDetectionInput struct {
	EmployeeID string  `json:"employeeId"`
	CameraID   int64   `json:"cameraId"`
	Score      float64 `json:"score"`
	FacePx     int     `json:"facePx"`
	DetectedAt string  `json:"detectedAt"`
}

// CameraDetectionResult is the answer to the worker.
type CameraDetectionResult struct {
	Stored     bool   `json:"stored"`
	Deduped    bool   `json:"deduped"`
	ID         string `json:"id,omitempty"`
	WorkDate   string `json:"workDate,omitempty"`
	FirstShift bool   `json:"firstOfShift"`
}

// CameraWorkerCamera is one camera's live state as reported by the worker heartbeat.
type CameraWorkerCamera struct {
	ID          int64      `json:"id"`
	Name        string     `json:"name"`
	State       string     `json:"state"` // streaming | connecting | error
	FPS         float64    `json:"fps"`
	Faces       int        `json:"faces"`
	LastFrameAt *time.Time `json:"lastFrameAt,omitempty"`
	LastError   string     `json:"lastError,omitempty"`
}

// CameraWorkerHeartbeat is POSTed by the worker every ~15 s.
type CameraWorkerHeartbeat struct {
	WorkerID  string               `json:"workerId"`
	Device    string               `json:"device"` // e.g. "CUDAExecutionProvider"
	Templates int                  `json:"templates"`
	Cameras   []CameraWorkerCamera `json:"cameras"`
}

// CameraWorkerStatus is what the web shows about the worker.
type CameraWorkerStatus struct {
	Online          bool                 `json:"online"`
	WorkerID        string               `json:"workerId"`
	Device          string               `json:"device"`
	Templates       int                  `json:"templates"`
	LastHeartbeatAt *time.Time           `json:"lastHeartbeatAt"`
	Cameras         []CameraWorkerCamera `json:"cameras"`
	Streaming       int                  `json:"streaming"`
}

// CameraTemplate is one employee's enrolled embeddings for the worker.
type CameraTemplate struct {
	EmployeeID string      `json:"employeeId"`
	Name       string      `json:"name"`
	Vectors    [][]float32 `json:"vectors"`
}

// CameraWorkerConfig is the worker's runtime config (cameras + matching knobs).
type CameraWorkerConfig struct {
	Cameras              []AttendanceCamera `json:"cameras"`
	MatchThreshold       float64            `json:"matchThreshold"`
	MatchMargin          float64            `json:"matchMargin"`
	MinFacePx            int                `json:"minFacePx"`
	FrameIntervalMs      int                `json:"frameIntervalMs"`
	ConfirmHits          int                `json:"confirmHits"`
	DedupSec             int                `json:"dedupSec"`
	TemplatesFingerprint string             `json:"templatesFingerprint"`
}

// CameraAttendanceService owns detections, the PC internet gate and the worker contract.
type CameraAttendanceService struct {
	repo   *repository.CameraAttendanceRepo
	ta     *repository.TimeAttendanceRepo
	emps   *repository.EmployeeRepo
	cctv   *CCTVService
	face   *FaceService
	cfg    config.CameraAttendanceConfig
	notify func(employeeID string) int
	// gateEnabled overrides cfg.GateEnabled when set (org runtime settings × env).
	gateEnabled func() bool

	mu        sync.Mutex
	heartbeat *CameraWorkerHeartbeat
	beatAt    time.Time
}

func NewCameraAttendanceService(
	repo *repository.CameraAttendanceRepo,
	ta *repository.TimeAttendanceRepo,
	emps *repository.EmployeeRepo,
	cctv *CCTVService,
	face *FaceService,
	cfg config.CameraAttendanceConfig,
) *CameraAttendanceService {
	if cfg.DedupSec < 0 {
		cfg.DedupSec = 0
	}
	if cfg.MaxSnapshotBytes <= 0 {
		cfg.MaxSnapshotBytes = 2 << 20
	}
	return &CameraAttendanceService{repo: repo, ta: ta, emps: emps, cctv: cctv, face: face, cfg: cfg}
}

// SetNotifier pokes one employee's PC (presence socket) after a detection.
func (s *CameraAttendanceService) SetNotifier(fn func(employeeID string) int) { s.notify = fn }

// SetGateEnabledFunc lets org runtime settings (hybrid with env) control the gate.
func (s *CameraAttendanceService) SetGateEnabledFunc(fn func() bool) { s.gateEnabled = fn }

func (s *CameraAttendanceService) gateOn() bool {
	if s.gateEnabled != nil {
		return s.gateEnabled()
	}
	return s.cfg.GateEnabled
}

func (s *CameraAttendanceService) MediaDir() string { return s.cfg.MediaDir }

// ── shift window ─────────────────────────────────────────────────────────

// currentWindow returns the employee's work date and its window [start, end) at now.
// The day shift window is the calendar day; a night shift's window is centred on the shift.
func (s *CameraAttendanceService) currentWindow(ctx context.Context, employeeID string, at time.Time) (
	sched *repository.ScheduleRecord, workDate, start, end time.Time, err error) {
	// Same schedule source as attendance and /schedules/me: an employee who holds only
	// extra / replacement shifts (no main shift) still gets a window instead of no_shift.
	sched, err = (&TimeAttendanceService{repo: s.ta}).loadSchedule(ctx, employeeID)
	if err != nil {
		return
	}
	loc := time.UTC
	if sched != nil {
		if l, lerr := time.LoadLocation(sched.Timezone); lerr == nil {
			loc = l
		}
	}
	workDate = workDateFor(at.In(loc), loc, sched)
	start, end = workWindow(workDate, loc, sched)
	return
}

// Gate answers the PC's camera gate question for the device's employee.
func (s *CameraAttendanceService) Gate(ctx context.Context, employeeID string) (*CameraGateStatus, error) {
	now := time.Now().UTC()
	st := &CameraGateStatus{Required: true, EmployeeID: employeeID, ServerTime: now}
	if !s.gateOn() {
		st.Required, st.Allowed, st.Reason = false, true, CameraGateDisabled
		return st, nil
	}
	sched, workDate, start, end, err := s.currentWindow(ctx, employeeID, now)
	if err != nil {
		return nil, err
	}
	st.WorkDate = workDate.Format("2006-01-02")
	ws, we := start.UTC(), end.UTC()
	st.WindowStart, st.WindowEnd = &ws, &we

	// A detection already in this shift wins (even if the face was revoked later today).
	ev, err := s.repo.FirstInWindow(ctx, employeeID, start, end)
	if err != nil {
		return nil, err
	}
	if ev != nil && sched != nil {
		seen := ev.DetectedAt.UTC()
		st.Allowed, st.Reason, st.SeenAt, st.CameraName = true, CameraGateSeen, &seen, ev.CameraName
		return st, nil
	}
	if sched == nil {
		st.Reason = CameraGateNoShift
		return st, nil
	}
	hasFace, err := s.repo.HasActiveFace(ctx, employeeID)
	if err != nil {
		return nil, err
	}
	if !hasFace {
		st.Reason = CameraGateNoFace
		return st, nil
	}
	st.Reason = CameraGateNotSeen
	return st, nil
}

// ── worker contract ──────────────────────────────────────────────────────

func (s *CameraAttendanceService) WorkerConfig(ctx context.Context) (*CameraWorkerConfig, error) {
	cams, err := s.cctv.AttendanceCameras(ctx)
	if err != nil {
		return nil, err
	}
	fp, err := s.repo.TemplatesFingerprint(ctx)
	if err != nil {
		return nil, err
	}
	return &CameraWorkerConfig{
		Cameras:              cams,
		MatchThreshold:       s.cfg.MatchThreshold,
		MatchMargin:          s.cfg.MatchMargin,
		MinFacePx:            s.cfg.MinFacePx,
		FrameIntervalMs:      s.cfg.FrameIntervalMs,
		ConfirmHits:          s.cfg.ConfirmHits,
		DedupSec:             s.cfg.DedupSec,
		TemplatesFingerprint: fp,
	}, nil
}

// Templates returns every enrolled employee's decrypted embeddings (with the fingerprint).
func (s *CameraAttendanceService) Templates(ctx context.Context) (string, []CameraTemplate, error) {
	fp, err := s.repo.TemplatesFingerprint(ctx)
	if err != nil {
		return "", nil, err
	}
	rows, err := s.repo.ListActiveTemplates(ctx)
	if err != nil {
		return "", nil, err
	}
	byEmp := map[string]*CameraTemplate{}
	order := []string{}
	for _, r := range rows {
		vec, err := s.face.DecryptEmbedding(r.Ciphertext, r.Nonce)
		if err != nil {
			log.Printf("[camera-attendance] skip embedding of %s: %v", r.EmployeeID, err)
			continue
		}
		t, ok := byEmp[r.EmployeeID]
		if !ok {
			t = &CameraTemplate{EmployeeID: r.EmployeeID, Name: r.EmployeeName}
			byEmp[r.EmployeeID] = t
			order = append(order, r.EmployeeID)
		}
		t.Vectors = append(t.Vectors, vec)
	}
	out := make([]CameraTemplate, 0, len(order))
	for _, id := range order {
		out = append(out, *byEmp[id])
	}
	return fp, out, nil
}

func (s *CameraAttendanceService) RecordHeartbeat(hb CameraWorkerHeartbeat) {
	s.mu.Lock()
	defer s.mu.Unlock()
	cp := hb
	s.heartbeat = &cp
	s.beatAt = time.Now().UTC()
}

func (s *CameraAttendanceService) WorkerStatus() CameraWorkerStatus {
	s.mu.Lock()
	defer s.mu.Unlock()
	st := CameraWorkerStatus{Cameras: []CameraWorkerCamera{}}
	if s.heartbeat == nil {
		return st
	}
	at := s.beatAt
	st.LastHeartbeatAt = &at
	st.Online = time.Since(at) < 60*time.Second
	st.WorkerID = s.heartbeat.WorkerID
	st.Device = s.heartbeat.Device
	st.Templates = s.heartbeat.Templates
	st.Cameras = append(st.Cameras, s.heartbeat.Cameras...)
	sort.Slice(st.Cameras, func(i, j int) bool { return st.Cameras[i].Name < st.Cameras[j].Name })
	for _, c := range st.Cameras {
		if c.State == "streaming" {
			st.Streaming++
		}
	}
	return st
}

// RecordDetection stores one worker detection (+ optional JPEG snapshot) and wakes the PC.
func (s *CameraAttendanceService) RecordDetection(ctx context.Context, in CameraDetectionInput, snapshot []byte) (*CameraDetectionResult, error) {
	in.EmployeeID = strings.TrimSpace(in.EmployeeID)
	if in.EmployeeID == "" || in.CameraID <= 0 {
		return nil, fmt.Errorf("%w: employeeId and cameraId are required", ErrCameraAttendanceInvalid)
	}
	emp, err := s.emps.GetByEmployeeID(ctx, in.EmployeeID)
	if err != nil {
		return nil, err
	}
	if emp == nil {
		return nil, fmt.Errorf("%w: unknown employee %s", ErrCameraAttendanceInvalid, in.EmployeeID)
	}
	camName, site, ok, err := s.cctv.CameraLabel(ctx, in.CameraID)
	if err != nil {
		return nil, err
	}
	if !ok {
		return nil, fmt.Errorf("%w: unknown camera %d", ErrCameraAttendanceInvalid, in.CameraID)
	}

	now := time.Now().UTC()
	detectedAt := now
	if t, perr := time.Parse(time.RFC3339Nano, strings.TrimSpace(in.DetectedAt)); perr == nil {
		// Trust the worker clock only within a sane window (same host as the API in practice).
		if t.Before(now.Add(time.Minute)) && t.After(now.Add(-10*time.Minute)) {
			detectedAt = t.UTC()
		}
	}

	if s.cfg.DedupSec > 0 {
		last, err := s.repo.LastDetectionAt(ctx, in.EmployeeID, in.CameraID)
		if err != nil {
			return nil, err
		}
		if last != nil && detectedAt.Sub(*last) < time.Duration(s.cfg.DedupSec)*time.Second && !detectedAt.Before(*last) {
			return &CameraDetectionResult{Deduped: true}, nil
		}
	}

	sched, workDate, start, end, err := s.currentWindow(ctx, in.EmployeeID, detectedAt)
	if err != nil {
		return nil, err
	}
	prior, err := s.repo.FirstInWindow(ctx, in.EmployeeID, start, end)
	if err != nil {
		return nil, err
	}

	id := uuid.NewString()
	ev := repository.CameraAttendanceEvent{
		ID: id, EmployeeID: in.EmployeeID, CameraName: camName, SiteName: site,
		DetectedAt: detectedAt, WorkDate: workDate, Score: in.Score, FacePx: in.FacePx,
	}
	camID := in.CameraID
	ev.CameraID = &camID
	if rel, n, ok := s.saveSnapshot(id, detectedAt, snapshot); ok {
		ev.SnapshotRelPath, ev.SnapshotBytes = rel, n
	}
	if err := s.repo.InsertEvent(ctx, ev); err != nil {
		return nil, err
	}

	first := prior == nil
	if first {
		log.Printf("[camera-attendance] %s (%s) seen on %q score=%.3f — first in shift %s",
			emp.Name, in.EmployeeID, camName, in.Score, workDate.Format("2006-01-02"))
	}
	// Wake the PC so its camera gate opens within seconds (first detection of the shift;
	// later detections poke too in case the PC missed the first push while offline).
	if s.notify != nil && sched != nil {
		s.notify(in.EmployeeID)
	}
	return &CameraDetectionResult{Stored: true, ID: id, WorkDate: workDate.Format("2006-01-02"), FirstShift: first}, nil
}

func (s *CameraAttendanceService) saveSnapshot(id string, at time.Time, data []byte) (string, int, bool) {
	if len(data) < 4 || int64(len(data)) > s.cfg.MaxSnapshotBytes || data[0] != 0xFF || data[1] != 0xD8 {
		return "", 0, false
	}
	rel := filepath.ToSlash(filepath.Join(at.Format("2006"), at.Format("01"), at.Format("02"), id+".jpg"))
	abs := filepath.Join(s.cfg.MediaDir, filepath.FromSlash(rel))
	if err := os.MkdirAll(filepath.Dir(abs), 0o755); err != nil {
		log.Printf("[camera-attendance] snapshot dir: %v", err)
		return "", 0, false
	}
	if err := os.WriteFile(abs, data, 0o644); err != nil {
		log.Printf("[camera-attendance] snapshot write: %v", err)
		return "", 0, false
	}
	return rel, len(data), true
}

// ── admin reads ──────────────────────────────────────────────────────────

func parseCamWorkDate(raw string) (time.Time, error) {
	raw = strings.TrimSpace(raw)
	if raw == "" {
		n := time.Now()
		return time.Date(n.Year(), n.Month(), n.Day(), 0, 0, 0, 0, time.UTC), nil
	}
	return time.Parse("2006-01-02", raw)
}

// CameraDayItem is one employee row on the Camera Attendance page.
type CameraDayItem struct {
	EmployeeID      string     `json:"employeeId"`
	EmployeeName    string     `json:"employeeName"`
	Department      string     `json:"department"`
	Status          string     `json:"status"` // present | not_seen | no_face | no_shift
	FirstSeenAt     *time.Time `json:"firstSeenAt"`
	LastSeenAt      *time.Time `json:"lastSeenAt"`
	Detections      int        `json:"detections"`
	BestScore       float64    `json:"bestScore"`
	FirstEventID    string     `json:"firstEventId"`
	FirstCameraName string     `json:"firstCameraName"`
	HasSnapshot     bool       `json:"hasSnapshot"`
	HasFace         bool       `json:"hasFace"`
	HasShift        bool       `json:"hasShift"`
}

type CameraDayPage struct {
	Data       []CameraDayItem `json:"data"`
	Total      int             `json:"total"`
	Page       int             `json:"page"`
	PerPage    int             `json:"perPage"`
	TotalPages int             `json:"totalPages"`
	Date       string          `json:"date"`
}

func camPageBounds(page, perPage int) (int, int) {
	if page < 1 {
		page = 1
	}
	if perPage < 1 || perPage > 100 {
		perPage = 30
	}
	return page, perPage
}

func camTotalPages(total, perPage int) int {
	if total == 0 {
		return 1
	}
	return (total + perPage - 1) / perPage
}

func (s *CameraAttendanceService) ListDay(ctx context.Context, date, search, status string, page, perPage int) (*CameraDayPage, error) {
	d, err := parseCamWorkDate(date)
	if err != nil {
		return nil, fmt.Errorf("%w: date must be YYYY-MM-DD", ErrCameraAttendanceInvalid)
	}
	page, perPage = camPageBounds(page, perPage)
	repoStatus := ""
	switch status {
	case "present":
		repoStatus = "present"
	case "not_seen":
		repoStatus = "absent"
	}
	rows, total, err := s.repo.ListDay(ctx, repository.CameraDayFilter{
		WorkDate: d, Search: search, Status: repoStatus, Limit: perPage, Offset: (page - 1) * perPage,
	})
	if err != nil {
		return nil, err
	}
	items := make([]CameraDayItem, 0, len(rows))
	for _, r := range rows {
		st := "not_seen"
		switch {
		case r.FirstSeenAt != nil:
			st = "present"
		case !r.HasShift:
			st = "no_shift"
		case !r.HasFace:
			st = "no_face"
		}
		items = append(items, CameraDayItem{
			EmployeeID: r.EmployeeID, EmployeeName: r.EmployeeName, Department: r.Department, Status: st,
			FirstSeenAt: r.FirstSeenAt, LastSeenAt: r.LastSeenAt, Detections: r.Detections, BestScore: r.BestScore,
			FirstEventID: r.FirstEventID, FirstCameraName: r.FirstCameraName, HasSnapshot: r.FirstHasSnap,
			HasFace: r.HasFace, HasShift: r.HasShift,
		})
	}
	return &CameraDayPage{Data: items, Total: total, Page: page, PerPage: perPage,
		TotalPages: camTotalPages(total, perPage), Date: d.Format("2006-01-02")}, nil
}

// CameraEventItem is one detection on the page / dialog.
type CameraEventItem struct {
	ID           string    `json:"id"`
	EmployeeID   string    `json:"employeeId"`
	EmployeeName string    `json:"employeeName"`
	CameraID     *int64    `json:"cameraId"`
	CameraName   string    `json:"cameraName"`
	SiteName     string    `json:"siteName"`
	DetectedAt   time.Time `json:"detectedAt"`
	WorkDate     string    `json:"workDate"`
	Score        float64   `json:"score"`
	FacePx       int       `json:"facePx"`
	HasSnapshot  bool      `json:"hasSnapshot"`
}

type CameraEventPage struct {
	Data       []CameraEventItem `json:"data"`
	Total      int               `json:"total"`
	Page       int               `json:"page"`
	PerPage    int               `json:"perPage"`
	TotalPages int               `json:"totalPages"`
}

func (s *CameraAttendanceService) ListEvents(ctx context.Context, employeeID, date string, cameraID int64, page, perPage int) (*CameraEventPage, error) {
	page, perPage = camPageBounds(page, perPage)
	f := repository.CameraEventFilter{EmployeeID: strings.TrimSpace(employeeID), CameraID: cameraID,
		Limit: perPage, Offset: (page - 1) * perPage}
	if strings.TrimSpace(date) != "" {
		d, err := parseCamWorkDate(date)
		if err != nil {
			return nil, fmt.Errorf("%w: date must be YYYY-MM-DD", ErrCameraAttendanceInvalid)
		}
		f.WorkDate = &d
	}
	rows, total, err := s.repo.ListEvents(ctx, f)
	if err != nil {
		return nil, err
	}
	items := make([]CameraEventItem, 0, len(rows))
	for _, r := range rows {
		items = append(items, CameraEventItem{
			ID: r.ID, EmployeeID: r.EmployeeID, EmployeeName: r.EmployeeName, CameraID: r.CameraID,
			CameraName: r.CameraName, SiteName: r.SiteName, DetectedAt: r.DetectedAt,
			WorkDate: r.WorkDate.Format("2006-01-02"), Score: r.Score, FacePx: r.FacePx,
			HasSnapshot: r.SnapshotRelPath != "",
		})
	}
	return &CameraEventPage{Data: items, Total: total, Page: page, PerPage: perPage, TotalPages: camTotalPages(total, perPage)}, nil
}

// CameraSummary is the tile row + worker state.
type CameraSummary struct {
	Date       string             `json:"date"`
	Employees  int                `json:"employees"`
	Present    int                `json:"present"`
	NotSeen    int                `json:"notSeen"`
	NoFace     int                `json:"noFace"`
	Detections int                `json:"detections"`
	GateOn     bool               `json:"gateEnabled"`
	Worker     CameraWorkerStatus `json:"worker"`
}

func (s *CameraAttendanceService) Summary(ctx context.Context, date string) (*CameraSummary, error) {
	d, err := parseCamWorkDate(date)
	if err != nil {
		return nil, fmt.Errorf("%w: date must be YYYY-MM-DD", ErrCameraAttendanceInvalid)
	}
	total, seen, noFace, n, err := s.repo.DayCounts(ctx, d)
	if err != nil {
		return nil, err
	}
	return &CameraSummary{Date: d.Format("2006-01-02"), Employees: total, Present: seen,
		NotSeen: total - seen, NoFace: noFace, Detections: n, GateOn: s.gateOn(), Worker: s.WorkerStatus()}, nil
}

// SnapshotPath returns the absolute JPEG path of a detection (ErrCameraAttendanceNotFound if none).
func (s *CameraAttendanceService) SnapshotPath(ctx context.Context, id string) (string, error) {
	if _, err := uuid.Parse(id); err != nil {
		return "", ErrCameraAttendanceNotFound
	}
	ev, err := s.repo.GetEvent(ctx, id)
	if err != nil {
		return "", err
	}
	if ev == nil || ev.SnapshotRelPath == "" {
		return "", ErrCameraAttendanceNotFound
	}
	root, err := filepath.Abs(s.cfg.MediaDir)
	if err != nil {
		return "", err
	}
	abs := filepath.Join(root, filepath.FromSlash(ev.SnapshotRelPath))
	if !strings.HasPrefix(abs, root+string(os.PathSeparator)) {
		return "", ErrCameraAttendanceNotFound
	}
	return abs, nil
}
