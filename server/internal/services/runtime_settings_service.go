package services

import (
	"context"
	"log"
	"sync"
	"sync/atomic"

	"github.com/alpha-ai-tracker/server/internal/dto"
	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/alpha-ai-tracker/server/internal/repository"
)

// RuntimeSettingsPermission is the RBAC key for Settings → Tracking / Runtime Policies.
const RuntimeSettingsPermission = "settings/tracking"

// HybridRuntimeKeys need both the web flag AND the local ALPHA_* env kill-switch.
var HybridRuntimeKeys = []string{
	"dlpEnabled", "antivirus", "cameraGate", "screenGuard", "liveStream",
}

// LiveStreamEnabler lets the SFU hub flip Enabled without a process restart.
type LiveStreamEnabler interface {
	SetEnabled(enabled bool)
}

// RuntimeSettingsService is the web-facing source of truth for fleet feature flags.
type RuntimeSettingsService struct {
	repo    *repository.RuntimeSettingsRepo
	dlp     *DlpService
	envLive bool // LIVE_STREAM_ENABLED from env (hybrid floor)
	envCam  bool // CAMERA_ATTENDANCE_GATE_ENABLED from env
	envDlp  bool // unused on server; documented for symmetry
	cache   atomic.Pointer[models.OrgRuntimeSettings]
	stream  LiveStreamEnabler
	mu      sync.Mutex
}

func NewRuntimeSettingsService(
	repo *repository.RuntimeSettingsRepo,
	dlp *DlpService,
	envLiveStream bool,
	envCameraGate bool,
) *RuntimeSettingsService {
	return &RuntimeSettingsService{
		repo:    repo,
		dlp:     dlp,
		envLive: envLiveStream,
		envCam:  envCameraGate,
	}
}

// SetLiveStreamEnabler wires the SFU hub for hot live-stream toggles.
func (s *RuntimeSettingsService) SetLiveStreamEnabler(h LiveStreamEnabler) {
	s.stream = h
}

// LoadCache reads DB into memory (call once at boot after migrations).
func (s *RuntimeSettingsService) LoadCache(ctx context.Context) error {
	cur, err := s.repo.Get(ctx)
	if err != nil {
		return err
	}
	s.cache.Store(&cur)
	s.applySideEffects(cur)
	log.Printf("[runtime-settings] loaded (liveStream=%v cameraGate=%v dlp=%v)",
		cur.LiveStream, cur.CameraGate, cur.DlpEnabled)
	return nil
}

func (s *RuntimeSettingsService) Current() models.OrgRuntimeSettings {
	if p := s.cache.Load(); p != nil {
		return *p
	}
	return models.OrgRuntimeSettings{
		UsbBlock: true, FileTransferBlock: true, NetworkLockdown: true, AppBlock: true,
		FaceVerify: true, ScreenGuard: true, Webcam: true, Screenshots: true,
		LiveStream: true, Antivirus: true, CameraGate: true, LoginReboot: true,
		LogonHours: true, PolicyGate: true, DlpEnabled: true,
		DownloadBlock: false, UploadBlock: false, PortBlock: true,
		ScreenGuardWatch: true, ScreenGuardEarbuds: true, ClockSync: true, ScreenCaptureBlock: true,
		DiskChangeAlerts: true, OfflineTamperSiren: true,
		WifiAlerts: true, WifiBlock: false, Watermark: true,
	}
}

// CameraGateEnabled is hybrid: env floor AND org flag.
func (s *RuntimeSettingsService) CameraGateEnabled() bool {
	return s.envCam && s.Current().CameraGate
}

// LiveStreamEnabled is hybrid: env floor AND org flag.
func (s *RuntimeSettingsService) LiveStreamEnabled() bool {
	return s.envLive && s.Current().LiveStream
}

func (s *RuntimeSettingsService) Get(ctx context.Context) (*dto.RuntimeSettingsResponse, error) {
	cur, err := s.repo.Get(ctx)
	if err != nil {
		return nil, err
	}
	s.cache.Store(&cur)
	return &dto.RuntimeSettingsResponse{
		OrgRuntimeSettings: cur,
		HybridKeys:         append([]string(nil), HybridRuntimeKeys...),
	}, nil
}

// RuntimeDependsOn: what each runtime switch needs to do anything on the PC. Turning a switch on
// turns these on too (see Update). Mirrored in web/src/app/(app)/settings/tracking/page.tsx.
var RuntimeDependsOn = map[string][]string{
	"usbBlock":           {"dlpEnabled"},
	"fileTransferBlock":  {"dlpEnabled"},
	"downloadBlock":      {"dlpEnabled"},
	"uploadBlock":        {"dlpEnabled"},
	"portBlock":          {"dlpEnabled"},
	"networkLockdown":    {"dlpEnabled"},
	"appBlock":           {"dlpEnabled"},
	"logonHours":         {"dlpEnabled"},
	"loginReboot":        {"dlpEnabled"},
	"policyGate":         {"dlpEnabled"},
	"cameraGate":         {"dlpEnabled"},
	"screenCaptureBlock": {"dlpEnabled"},
	"diskChangeAlerts":   {"dlpEnabled"},
	"offlineTamperSiren": {"dlpEnabled"},
	"wifiAlerts":         {"dlpEnabled"},
	"wifiBlock":          {"dlpEnabled"},
	"screenGuard":        {"webcam"},
	// ScreenGuard v3.1 wearables: the PC's ScreenGuard does the detection.
	"screenguardWatch":   {"screenGuard"},
	"screenguardEarbuds": {"screenGuard"},
}

// noCascadeOff: dependents kept as they are when what they need is switched off.
var noCascadeOff = map[string]bool{"screenguardWatch": true, "screenguardEarbuds": true}

// cascadeRuntimePatch applies RuntimeDependsOn to a switch patch: off cascades to dependents
// (except noCascadeOff), on pulls in what the switch needs.
func cascadeRuntimePatch(patch map[string]bool) {
	// A switch turned OFF also turns off everything that needs it (DLP master off = every blocker
	// off; webcam off = ScreenGuard off). An explicit "off" wins over an "on" in the same request.
	for {
		changed := false
		for key, on := range patch {
			if on {
				continue
			}
			for dependent, deps := range RuntimeDependsOn {
				// Wearable switches are not cascaded off with ScreenGuard: the PC only runs them while
				// ScreenGuard is on anyway, and keeping them stored means a ScreenGuard off/on does not
				// silently leave watch / earbuds detection off.
				if noCascadeOff[dependent] {
					continue
				}
				for _, d := range deps {
					if d == key {
						if v, set := patch[dependent]; !set || v {
							patch[dependent] = false
							changed = true
						}
					}
				}
			}
		}
		if !changed {
			break
		}
	}

	// A switch turned on also turns on what it needs (same table as the web page): every blocker
	// runs only with DLP master on; ScreenGuard reads the webcam monitoring's picture.
	for {
		changed := false
		for key, on := range patch {
			if !on {
				continue
			}
			for _, dep := range RuntimeDependsOn[key] {
				if v, set := patch[dep]; !set || !v {
					patch[dep] = true
					changed = true
				}
			}
		}
		if !changed {
			break
		}
	}
}

func (s *RuntimeSettingsService) Update(ctx context.Context, req dto.UpdateRuntimeSettingsRequest, userID string) (*dto.RuntimeSettingsResponse, error) {
	s.mu.Lock()
	defer s.mu.Unlock()

	patch := map[string]bool{}
	put := func(key string, v *bool) {
		if v != nil {
			patch[key] = *v
		}
	}
	put("usbBlock", req.UsbBlock)
	put("fileTransferBlock", req.FileTransferBlock)
	put("networkLockdown", req.NetworkLockdown)
	put("appBlock", req.AppBlock)
	put("faceVerify", req.FaceVerify)
	put("screenGuard", req.ScreenGuard)
	put("webcam", req.Webcam)
	put("screenshots", req.Screenshots)
	put("liveStream", req.LiveStream)
	put("antivirus", req.Antivirus)
	put("cameraGate", req.CameraGate)
	put("loginReboot", req.LoginReboot)
	put("logonHours", req.LogonHours)
	put("policyGate", req.PolicyGate)
	put("dlpEnabled", req.DlpEnabled)
	put("downloadBlock", req.DownloadBlock)
	put("uploadBlock", req.UploadBlock)
	put("portBlock", req.PortBlock)
	put("screenguardWatch", req.ScreenGuardWatch)
	put("screenguardEarbuds", req.ScreenGuardEarbuds)
	put("clockSync", req.ClockSync)
	put("screenCaptureBlock", req.ScreenCaptureBlock)
	put("diskChangeAlerts", req.DiskChangeAlerts)
	put("offlineTamperSiren", req.OfflineTamperSiren)
	put("wifiAlerts", req.WifiAlerts)
	put("wifiBlock", req.WifiBlock)
	put("watermark", req.Watermark)

	cascadeRuntimePatch(patch)

	var by *string
	if userID != "" {
		by = &userID
	}
	cur, err := s.repo.Update(ctx, patch, by)
	if err != nil {
		return nil, err
	}
	s.cache.Store(&cur)
	s.applySideEffects(cur)

	// Auto-publish so connected PCs pull clientFlags immediately (DLP Policy Version Rule).
	if s.dlp != nil {
		s.dlp.publishAfterDraftMutation(ctx, userID)
	}

	return &dto.RuntimeSettingsResponse{
		OrgRuntimeSettings: cur,
		HybridKeys:         append([]string(nil), HybridRuntimeKeys...),
	}, nil
}

func (s *RuntimeSettingsService) applySideEffects(cur models.OrgRuntimeSettings) {
	if s.stream != nil {
		s.stream.SetEnabled(s.envLive && cur.LiveStream)
	}
}
