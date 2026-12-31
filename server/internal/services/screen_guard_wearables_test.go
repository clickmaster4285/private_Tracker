package services

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/alpha-ai-tracker/server/internal/models"
	"github.com/alpha-ai-tracker/server/internal/repository"
)

func TestScreenGuardWearableAlerts(t *testing.T) {
	for _, tc := range []struct {
		event, wantType, wantText string
	}{
		{"WRISTWATCH_ALERT", "wristwatch", "A wristwatch / smartwatch was seen on the employee at the PC (87% sure)."},
		{"EARBUDS_ALERT", "earbuds", "Earbuds or a handsfree were seen on the employee at the PC (64% sure)."},
	} {
		if !ScreenGuardEventTypes[tc.event] {
			t.Fatalf("%s not accepted", tc.event)
		}
		if !isScreenGuardAlert(tc.event) {
			t.Fatalf("%s not copied to the alert inbox", tc.event)
		}
		conf := 0.87
		if tc.event == "EARBUDS_ALERT" {
			conf = 0.64
		}
		// Alert without lock (older PCs / lock off): plain alert text, no lock.
		payload, _ := json.Marshal(map[string]any{"conf": conf, "count": 1,
			"boxes": [][]float64{{1, 2, 3, 4, conf}}, "stats": map[string]any{}})
		ev := &repository.ScreenGuardEvent{EventType: tc.event, Payload: payload}
		if isLockingAlert(ev) {
			t.Fatalf("%s without lock flag must not lock", tc.event)
		}
		typ, sev, note := screenGuardAlertText(ev)
		if typ != tc.wantType || sev != "high" || note != tc.wantText {
			t.Fatalf("%s → %q %q %q", tc.event, typ, sev, note)
		}
	}
	// Watch, earbuds and USB lock the PC when the PC says so, and the inbox text says it was locked.
	lockPayload, _ := json.Marshal(map[string]any{"conf": 0.87, "count": 1, "lock": true, "device": "Kingston"})
	for _, event := range []string{"WRISTWATCH_ALERT", "EARBUDS_ALERT", "USB_ALERT"} {
		ev := &repository.ScreenGuardEvent{EventType: event, Payload: lockPayload}
		if !isLockingAlert(ev) {
			t.Fatalf("%s with lock=true must lock", event)
		}
		if _, _, note := screenGuardAlertText(ev); !strings.Contains(note, "was locked") {
			t.Fatalf("%s lock text: %q", event, note)
		}
	}
	// A presence event never locks, whatever its payload says.
	if isLockingAlert(&repository.ScreenGuardEvent{EventType: "PERSON_ABSENT", Payload: lockPayload}) {
		t.Fatal("PERSON_ABSENT must never lock")
	}
	// Without a confidence the sentence has no "% sure".
	ev := &repository.ScreenGuardEvent{EventType: "WRISTWATCH_ALERT", Payload: json.RawMessage(`{}`)}
	if _, _, note := screenGuardAlertText(ev); strings.Contains(note, "%") {
		t.Fatalf("unexpected confidence: %q", note)
	}
}

func TestScreenGuardModelAllowlistIsV31Flat(t *testing.T) {
	want := map[string]bool{"detector_model.onnx": true, "fusion_model.onnx": true, "fusion_config.json": true,
		"pose_model.onnx": true, "mouse_model.onnx": true}
	if len(ScreenGuardModelNames) != len(want) {
		t.Fatalf("allowlist = %v", ScreenGuardModelNames)
	}
	for _, n := range ScreenGuardModelNames {
		if !want[n] {
			t.Fatalf("unexpected model %q", n)
		}
	}
}

func TestClientFlagsWireWearables(t *testing.T) {
	s := models.OrgRuntimeSettings{ScreenGuard: true, ScreenGuardWatch: false, ScreenGuardEarbuds: true}
	b, _ := json.Marshal(s.ToWire())
	if !strings.Contains(string(b), `"screenguardWatch":false`) || !strings.Contains(string(b), `"screenguardEarbuds":true`) {
		t.Fatalf("wire = %s", b)
	}
	// A snapshot from before migration 107 (NULL columns) omits both keys.
	old, _ := json.Marshal(models.ClientFlagsWire{})
	if strings.Contains(string(old), "screenguardWatch") || strings.Contains(string(old), "screenguardEarbuds") {
		t.Fatalf("old snapshot must omit the keys: %s", old)
	}
	for _, k := range []string{"screenguardWatch", "screenguardEarbuds"} {
		if d := RuntimeDependsOn[k]; len(d) != 1 || d[0] != "screenGuard" {
			t.Fatalf("%s depends on %v", k, d)
		}
	}
}

// ScreenGuard off must not store watch / earbuds as off (a ScreenGuard off/on would otherwise leave
// wearable alerts off fleet-wide); turning a wearable on still pulls ScreenGuard + webcam on.
func TestRuntimeCascadeKeepsWearablesOnScreenGuardOff(t *testing.T) {
	off := map[string]bool{"screenGuard": false}
	cascadeRuntimePatch(off)
	if _, set := off["screenguardWatch"]; set {
		t.Fatalf("watch cascaded: %v", off)
	}
	if _, set := off["screenguardEarbuds"]; set {
		t.Fatalf("earbuds cascaded: %v", off)
	}
	web := map[string]bool{"webcam": false}
	cascadeRuntimePatch(web)
	if v, set := web["screenGuard"]; !set || v {
		t.Fatalf("webcam off must still turn screenGuard off: %v", web)
	}
	on := map[string]bool{"screenguardEarbuds": true}
	cascadeRuntimePatch(on)
	if !on["screenGuard"] || !on["webcam"] {
		t.Fatalf("earbuds on must pull screenGuard + webcam: %v", on)
	}
}

// The real server/models folder serves all 7 v3.1 files (skipped when the models are not on disk).
func TestScreenGuardManifestFromServerModels(t *testing.T) {
	dir := filepath.Join("..", "..", "models")
	if _, err := os.Stat(filepath.Join(dir, "detector_model.onnx")); err != nil {
		t.Skip("server/models not populated")
	}
	s := NewScreenGuardService(nil, t.TempDir(), dir, 0)
	got := s.Models()
	if len(got) != len(ScreenGuardModelNames) {
		t.Fatalf("manifest has %d of %d models: %+v", len(got), len(ScreenGuardModelNames), got)
	}
	for _, m := range got {
		if m.Size <= 0 || s.ModelPath(m.Name) == "" {
			t.Fatalf("bad entry %+v", m)
		}
	}
	if s.ModelPath("stage1_yolo_best.onnx") != "" || s.ModelPath("../.env") != "" {
		t.Fatal("non-allowlisted name resolved")
	}
}
