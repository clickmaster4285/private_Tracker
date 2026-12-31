package services

import (
	"path"
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"os"
	"path/filepath"
	"strings"
	"time"

	"github.com/alpha-ai-tracker/server/internal/filehash"
	"github.com/alpha-ai-tracker/server/internal/repository"
)

// ScreenGuardModelNames is the allowlist served to PCs (DeviceAuth). The PC runs ONNX only.
// ScreenGuard v3.1 (server/models, flat): 4-class detector (face, phone, wristwatch, earbuds),
// fusion (active vs passive phone), pose, on-demand COCO mouse veto. Faces use the face lock's
// det_10g + w600k_r50 (face package routes); YuNet + SFace were removed 2026-12-10.
var ScreenGuardModelNames = []string{
	"detector_model.onnx",
	"fusion_model.onnx",
	"fusion_config.json",
	"pose_model.onnx",
	"mouse_model.onnx",
}

var ScreenGuardEventTypes = map[string]bool{
	"SESSION_START": true, "PERSON_ENTER": true, "PERSON_ABSENT": true,
	"PERSON_RETURN": true, "CAPTURE_ALERT": true, "PERSON_ALERT": true, "SESSION_END": true,
	// v3.1 wearables (migration 107); USB storage plugged in while blocked (migration 133).
	"WRISTWATCH_ALERT": true, "EARBUDS_ALERT": true, "USB_ALERT": true,
}

// isScreenGuardAlert: event types copied into the one alert inbox (dlp_alerts, same id).
func isScreenGuardAlert(eventType string) bool {
	switch eventType {
	case "CAPTURE_ALERT", "PERSON_ALERT", "WRISTWATCH_ALERT", "EARBUDS_ALERT", "USB_ALERT":
		return true
	}
	return false
}

// ScreenGuardModel is one manifest entry.
type ScreenGuardModel struct {
	Name    string    `json:"name"`
	Size    int64     `json:"size"`
	ModTime time.Time `json:"modTime"`
	// SHA256 of the file (hex); the PC re-downloads a cached copy whose content differs.
	SHA256 string `json:"sha256,omitempty"`
}

type ScreenGuardService struct {
	repo         *repository.ScreenGuardRepo
	mediaDir     string
	modelsDir    string
	maxSnapBytes int64
}

func NewScreenGuardService(repo *repository.ScreenGuardRepo, mediaDir, modelsDir string, maxSnapBytes int64) *ScreenGuardService {
	if maxSnapBytes <= 0 {
		maxSnapBytes = 2 << 20
	}
	abs, err := filepath.Abs(mediaDir)
	if err == nil {
		mediaDir = abs
	}
	return &ScreenGuardService{repo: repo, mediaDir: mediaDir, modelsDir: modelsDir, maxSnapBytes: maxSnapBytes}
}

func (s *ScreenGuardService) MediaDir() string    { return s.mediaDir }
func (s *ScreenGuardService) ModelsDir() string   { return s.modelsDir }
func (s *ScreenGuardService) MaxSnapBytes() int64 { return s.maxSnapBytes }

// resolveModel finds an allowlisted model in the models dir (flat; an onnx/ sub-folder is also accepted).
func (s *ScreenGuardService) resolveModel(name string) string {
	ok := false
	for _, n := range ScreenGuardModelNames {
		if n == name {
			ok = true
			break
		}
	}
	if !ok {
		return ""
	}
	for _, dir := range s.modelDirs() {
		for _, p := range []string{filepath.Join(dir, name), filepath.Join(dir, "onnx", name)} {
			if st, err := os.Stat(p); err == nil && !st.IsDir() && st.Size() > 0 {
				return p
			}
		}
	}
	return ""
}

// modelDirs: the configured dir as given (relative to the working dir), then relative to the
// server folder next to bin\ — the API finds its models however it was started.
//
// Every model lives flat in server/models (SCREEN_GUARD_MODELS_DIR=models). "models" is also
// searched when the env points elsewhere, so a stale setting never leaves the PCs without models.
func (s *ScreenGuardService) modelDirs() []string {
	rels := []string{s.modelsDir}
	for _, alt := range []string{"models"} {
		if filepath.Clean(alt) != filepath.Clean(s.modelsDir) {
			rels = append(rels, alt)
		}
	}
	var dirs []string
	for _, rel := range rels {
		dirs = append(dirs, rel)
		if !filepath.IsAbs(rel) {
			if exe, err := os.Executable(); err == nil {
				base := filepath.Dir(filepath.Dir(exe)) // …/server/bin/x.exe → …/server
				dirs = append(dirs, filepath.Join(base, rel), filepath.Join(filepath.Dir(exe), rel))
			}
		}
	}
	return dirs
}

// Models lists every allowlisted model present on this API host.
func (s *ScreenGuardService) Models() []ScreenGuardModel {
	out := []ScreenGuardModel{}
	for _, n := range ScreenGuardModelNames {
		if p := s.resolveModel(n); p != "" {
			if st, err := os.Stat(p); err == nil {
				out = append(out, ScreenGuardModel{Name: n, Size: st.Size(), ModTime: st.ModTime().UTC(), SHA256: filehash.SHA256(p)})
			}
		}
	}
	return out
}

// ModelPath returns the on-disk path of an allowlisted model ("" when missing / not allowed).
func (s *ScreenGuardService) ModelPath(name string) string { return s.resolveModel(name) }

// writeMedia stores one JPEG under the media dir as {emp}/{yyyy}/{MM}/{dd}/{name} and returns its relative path.
func (s *ScreenGuardService) writeMedia(ev *repository.ScreenGuardEvent, name string, data []byte) (string, error) {
	t := ev.OccurredAt.UTC()
	rel := filepath.ToSlash(filepath.Join(ev.EmployeeID, t.Format("2006"), t.Format("01"), t.Format("02"), name))
	abs := filepath.Join(s.mediaDir, filepath.FromSlash(rel))
	if err := os.MkdirAll(filepath.Dir(abs), 0o755); err != nil {
		return "", err
	}
	tmp := abs + ".tmp"
	if err := os.WriteFile(tmp, data, 0o644); err != nil {
		return "", err
	}
	if err := os.Rename(tmp, abs); err != nil {
		_ = os.Remove(tmp)
		return "", err
	}
	return rel, nil
}

// CleanRelPath is where the clean (undrawn) webcam picture of an event is stored, or "" when the event
// has no snapshot. The file may not exist (alert from an older PC).
func CleanRelPath(ev *repository.ScreenGuardEvent) string {
	if ev == nil || ev.SnapshotRelPath == "" {
		return ""
	}
	return path.Join(path.Dir(ev.SnapshotRelPath), ev.ID+"_clean.jpg")
}

// Save stores one uploaded event (+ optional webcam JPEG snapshot + optional desktop screenshot JPEG).
// A bad / oversized desktop screenshot is dropped rather than failing the upload, so the alert itself
// is never lost. Replays return replay=true.
func (s *ScreenGuardService) Save(ctx context.Context, ev *repository.ScreenGuardEvent, snapshot, screen, clean []byte) (replay bool, err error) {
	if existing, err := s.repo.Get(ctx, ev.ID); err != nil {
		return false, err
	} else if existing != nil {
		if existing.EmployeeID != ev.EmployeeID {
			return false, errors.New("event id belongs to another employee")
		}
		return true, nil
	}

	if len(snapshot) > 0 {
		if int64(len(snapshot)) > s.maxSnapBytes {
			return false, fmt.Errorf("snapshot too large (max %d bytes)", s.maxSnapBytes)
		}
		if !bytes.HasPrefix(snapshot, []byte{0xFF, 0xD8, 0xFF}) {
			return false, errors.New("snapshot must be a JPEG")
		}
		rel, err := s.writeMedia(ev, ev.ID+".jpg", snapshot)
		if err != nil {
			return false, err
		}
		ev.SnapshotRelPath = rel
		ev.SnapshotBytes = len(snapshot)
		// Clean evidence copy (no drawings) sits next to the snapshot as <id>_clean.jpg; no DB column.
		if len(clean) > 0 && int64(len(clean)) <= s.maxSnapBytes && bytes.HasPrefix(clean, []byte{0xFF, 0xD8, 0xFF}) {
			if _, err := s.writeMedia(ev, ev.ID+"_clean.jpg", clean); err != nil {
				log.Printf("[screen-guard] clean picture for %s not stored: %v", ev.ID, err)
			}
		}
	}

	if len(screen) > 0 && int64(len(screen)) <= s.maxSnapBytes && bytes.HasPrefix(screen, []byte{0xFF, 0xD8, 0xFF}) {
		rel, err := s.writeMedia(ev, ev.ID+"_screen.jpg", screen)
		if err != nil {
			return false, err
		}
		ev.ScreenRelPath = rel
		ev.ScreenBytes = len(screen)
	}

	inserted, err := s.repo.Insert(ctx, ev)
	if err != nil {
		return false, err
	}
	// Every ScreenGuard alert also lands in the one alert inbox (bell / pop-up / All alerts page).
	if inserted && isScreenGuardAlert(ev.EventType) {
		t, sev, note := screenGuardAlertText(ev)
		action := "alerted"
		if isLockingAlert(ev) {
			action = "blocked"
		}
		if err := s.repo.MirrorToAlertInbox(ctx, ev, t, sev, action, note); err != nil {
			log.Printf("[screen-guard] copy alert %s to the alert inbox failed: %v", ev.ID, err)
		}
	}
	// The PC locked its screen for this alert: record the lock so an admin can unlock it.
	if isLockingAlert(ev) {
		if err := s.repo.CreateLock(ctx, ev); err != nil {
			return false, err
		}
	}
	return !inserted, nil
}

func (s *ScreenGuardService) Get(ctx context.Context, id string) (*repository.ScreenGuardEvent, error) {
	return s.repo.Get(ctx, id)
}

func (s *ScreenGuardService) List(ctx context.Context, f repository.ScreenGuardListFilter) ([]repository.ScreenGuardEvent, error) {
	return s.repo.List(ctx, f)
}

func (s *ScreenGuardService) Summary(ctx context.Context, f repository.ScreenGuardListFilter) (*repository.ScreenGuardSummary, error) {
	return s.repo.Summary(ctx, f)
}

// SnapshotPath resolves a stored snapshot, refusing anything outside the media dir.
func (s *ScreenGuardService) SnapshotPath(rel string) (string, error) {
	if rel == "" {
		return "", errors.New("no snapshot")
	}
	abs := filepath.Join(s.mediaDir, filepath.FromSlash(rel))
	if !strings.HasPrefix(filepath.Clean(abs), filepath.Clean(s.mediaDir)+string(filepath.Separator)) {
		return "", errors.New("invalid path")
	}
	return abs, nil
}

// ── Lock-on-capture ──

func (s *ScreenGuardService) GetLockByEvent(ctx context.Context, eventID string) (*repository.ScreenGuardLock, error) {
	l, err := s.repo.GetLockByEvent(ctx, eventID)
	if err != nil || l != nil {
		return l, err
	}
	// Self-heal: the alert was stored (e.g. by an older API build) but its lock row was not. The PC is
	// locked and waiting, so create the lock now from the stored alert.
	ev, err := s.repo.Get(ctx, eventID)
	if err != nil || ev == nil {
		return nil, err
	}
	if !isLockingAlert(ev) {
		return nil, nil
	}
	if err := s.repo.CreateLock(ctx, ev); err != nil {
		return nil, err
	}
	return s.repo.GetLockByEvent(ctx, eventID)
}

// isLockingAlert: a capture alert or a person alert (2+ faces / not the employee) that locked the PC.
// A wristwatch, earbuds or a USB stick lock the PC too when the PC says so (payload.lock); older PCs
// never send the flag for those.
func isLockingAlert(ev *repository.ScreenGuardEvent) bool {
	return isScreenGuardAlert(ev.EventType) && payloadFlag(ev.Payload, "lock")
}

func (s *ScreenGuardService) ListLocks(ctx context.Context, f repository.ScreenGuardLockFilter) ([]repository.ScreenGuardLock, error) {
	return s.repo.ListLocks(ctx, f)
}

func (s *ScreenGuardService) TouchLockPoll(ctx context.Context, eventID string) error {
	return s.repo.TouchLockPoll(ctx, eventID)
}

func (s *ScreenGuardService) AckLockUnlocked(ctx context.Context, eventID, employeeID string) (bool, error) {
	return s.repo.AckLockUnlocked(ctx, eventID, employeeID)
}

func (s *ScreenGuardService) UnlockAll(ctx context.Context, employeeID, userID, note string) (int64, error) {
	return s.repo.UnlockAll(ctx, employeeID, userID, note)
}

func (s *ScreenGuardService) Unlock(ctx context.Context, id int64, userID, note string) (bool, error) {
	return s.repo.Unlock(ctx, id, userID, note)
}

func payloadFlag(payload json.RawMessage, key string) bool {
	var m map[string]any
	if len(payload) == 0 || json.Unmarshal(payload, &m) != nil {
		return false
	}
	v, ok := m[key].(bool)
	return ok && v
}

// screenGuardAlertText: inbox type, severity and a plain sentence for a ScreenGuard alert.
func screenGuardAlertText(ev *repository.ScreenGuardEvent) (string, string, string) {
	var p struct {
		Reason    string   `json:"reason"`
		FaceCount int      `json:"face_count"`
		Lock      bool     `json:"lock"`
		Conf      *float64 `json:"conf"`
		Count     int      `json:"count"`
		Device    string   `json:"device"`
	}
	_ = json.Unmarshal(ev.Payload, &p)
	sure := func() string {
		c := p.Conf
		if c == nil {
			c = ev.CaptureProb
		}
		if c == nil || *c <= 0 {
			return ""
		}
		return fmt.Sprintf(" (%.0f%% sure)", *c*100)
	}
	switch ev.EventType {
	case "WRISTWATCH_ALERT":
		if p.Lock {
			return "wristwatch", "high", "A wristwatch / smartwatch was seen on the employee at the PC" + sure() + ". The PC screen was locked until an administrator unlocks it."
		}
		return "wristwatch", "high", "A wristwatch / smartwatch was seen on the employee at the PC" + sure() + "."
	case "EARBUDS_ALERT":
		if p.Lock {
			return "earbuds", "high", "Earbuds or a handsfree were seen on the employee at the PC" + sure() + ". The PC screen was locked until an administrator unlocks it."
		}
		return "earbuds", "high", "Earbuds or a handsfree were seen on the employee at the PC" + sure() + "."
	case "USB_ALERT":
		device := ""
		if p.Device != "" {
			device = ": " + p.Device
		}
		note := "USB storage device plugged in" + device + ". USB storage is blocked, the device was refused."
		if p.Lock {
			note += " The PC screen was locked until an administrator unlocks it."
		}
		// Same type and id as the alert the PC's service raises itself: the web shows one alert.
		return "usb_plugged_in", "high", note
	}
	locked := ""
	if p.Lock {
		locked = " The screen was locked."
	}
	switch {
	case p.Reason == "multiple_persons":
		n := ""
		if p.FaceCount > 1 {
			n = fmt.Sprintf(" (%d faces)", p.FaceCount)
		}
		return "multiple_persons", "high", "More than one person at the PC" + n + "." + locked
	case p.Reason == "unknown_person":
		return "unknown_person", "high", "A person who is not the signed-in employee was at the PC." + locked
	case p.Reason == "camera_blocked" || p.Reason == "camera_covered":
		return "camera_covered", "critical", "The camera was covered or blocked." + locked
	case ev.EventType == "CAPTURE_ALERT":
		prob := ""
		if ev.CaptureProb != nil {
			prob = fmt.Sprintf(" (%.0f%% sure)", *ev.CaptureProb*100)
		}
		return "phone_capture", "critical", "A phone was pointed at the screen" + prob + "." + locked
	default:
		r := p.Reason
		if r == "" {
			r = "screen_guard"
		}
		return r, "high", "ScreenGuard alert: " + strings.ReplaceAll(r, "_", " ") + "." + locked
	}
}
