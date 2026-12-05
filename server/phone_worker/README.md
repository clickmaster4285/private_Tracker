> **Alpha AI Tracker note (2026-12-05):** this folder is the ScreenGuard **v3.1** Python reference
> (copied from `screenguard_v3_handover`). The C# port on the PCs lives in `client/Services/ScreenGuard/`.
> Every ONNX model lives flat in **`server/models/`** (`SCREEN_GUARD_MODELS_DIR=models` in `server/.env`);
> the API serves exactly these files to PCs: `detector_model.onnx`, `fusion_model.onnx`,
> `fusion_config.json`, `pose_model.onnx`, `mouse_model.onnx`, `yunet.onnx`, `sface_model.onnx`.
> `.pt` training checkpoints and `export_onnx.py` are not kept here.

# ScreenGuard AI v3.1 — Developer Integration & Handover Guide

Self-contained, offline-ready, **100% Pure-ONNX** **4-Class Multi-Gadget Detection + Primary Operator Face ID** SDK and local REST/WebSocket microservice designed to drop directly into your existing application — with **zero PyTorch or Ultralytics dependencies at runtime**.

---

## 1. Executive Overview — What This System Detects

| Class ID | Class | Behavior in Pipeline | Alert Trigger |
| :---: | :--- | :--- | :--- |
| `0` | `face` | Primary Operator Face Lock (`YuNet + SFace`, `P01`, swap-resistant Re-ID) + `PRESENT`/`ABSENT` session timers | Emits `PERSON_ENTER` / `PERSON_ABSENT` / `PERSON_RETURN` |
| `1` | `phone` | **On-Demand COCO Mouse Veto** → **Stage 2 Safe Rules** (`DESK REST`, `EAR CALL`) → **Stage 3 `DualBranchFusionNet`** (`ACTIVE` capture vs. `PASSIVE` use) | `PHONE_CAPTURE_ALERT` (`3` consecutive frames with `p >= 0.50`) |
| `2` | `wristwatch` | Detection-only alert covering **square smartwatches & round analog watches**, backed by **Forearm-Segment Rescue** & **`P01` Pose Wrist-Zoom** | `WRISTWATCH_ALERT` (`2`-frame lock / `5`-frame flicker hold) |
| `3` | `earbuds` | Detection-only alert covering **wireless AirPods, wired earphones, & neckbands** | `EARBUDS_ALERT` (`3`-frame lock / `3`-frame clear) |

### Validated Model Performance (`v3.1` Pure ONNX)
- **Overall 4-class validation:** **`85.9% mAP@50`** | **`87.7%` Precision** | **`83.5%` Recall** | **`55.6% mAP@50-95`**
- **Held-out wearable test split (`302` images):** Square Smartwatches **`98.7%`** recall, Analog Watches **`97.5%`** recall, Earbuds **`86.4%`** recall (`91.9%` wristwatch `mAP@50`, `96.6%` face `mAP@50`).
- **ONNX Numerical Parity:** Stage 3 `DualBranchFusionNet` max abs diff vs. PyTorch = `7.15e-7`; Stage 1 `YOLO26x v3.1` matches PyTorch box-for-box.

---

## 2. Complete File-by-File Purpose Reference

### Root Folder (`server/phone_worker/`)
| File | Purpose | Required for Integration? |
| :--- | :--- | :---: |
| `config.yaml` | Single source of truth for all ONNX model paths, per-class thresholds, streak counts, alert toggles, camera settings, recording options, and API host/port. | **Yes** |
| `requirements.txt` | Minimal pure-ONNX Python dependencies (`numpy`, `opencv-python`, `pyyaml`, `onnxruntime`, plus optional `fastapi`/`uvicorn`). **No PyTorch or Ultralytics needed.** | **Yes** |
| `api_server.py` | Local loopback (`127.0.0.1:8765`) FastAPI + WebSocket microservice for non-Python apps (Electron, C#/.NET, React, Java, Node.js) or out-of-process integration. | Optional (for REST/WS) |
| `run_live.py` | Standalone CLI webcam launcher with keyboard controls and `--headless` / `--print-events` flags. | Optional (testing/CLI) |
| `smoke_test.py` | 1-command developer verification script — confirms all 6 ONNX models exist, verifies `torch`/`ultralytics` are NOT imported, and tests `ScreenGuardEngine` end-to-end. | Recommended first run |
| `start_live.bat` | Double-click Windows launcher for `run_live.py --print-events`. | Optional |
| `start_api.bat` | Double-click Windows launcher for `api_server.py` (`SCREENGUARD_OWN_CAMERA=0`). | Optional |
| `docs/architecture_diagram.md` | Mermaid system pipeline flowchart and host-app integration sequence diagram. | Reference |
| `README.md` | This developer integration manual. | Reference |

### Python SDK Package (`screenguard/`)
| File | Purpose |
| :--- | :--- |
| `screenguard/__init__.py` | Package entry point exporting `ScreenGuardEngine`, `StreakGate`, `load_config`, and `__version__` (`"3.1.0"`). |
| `screenguard/config.py` | Loads `config.yaml` and resolves every relative model and output path cleanly against the folder holding `config.yaml` (`server/phone_worker`); model paths are `../models/<file>` (safe regardless of current working directory). |
| `screenguard/engine.py` | **Main developer entrypoint (`ScreenGuardEngine`).** Orchestrates `FaceIdentityDetector`, `PrimaryFaceTracker`, `MultiGadgetDetector`, `StreakGate`s, `SessionTracker`, and `SessionRecorder`. Exposes `process_frame()`, `update_alert_config()`, `reset_primary()`, `run_webcam()`, and `close()`. |
| `screenguard/detector.py` | **Pure ONNX Runtime inference engine (`MultiGadgetDetector`).** Runs `detector_model.onnx` (4 classes), `pose_model.onnx` (17 keypoints), on-demand `mouse_model.onnx` (suppresses computer mice), `P01` pose wrist-zoom (recovers small/angled watches), Stage 2 safe rules, and `fusion_model.onnx` (active vs. passive phone capture). |
| `screenguard/face_session.py` | Contains `FaceIdentityDetector` (YuNet + SFace), hardened `PrimaryFaceTracker` (`P01` enrollment, `0.38` cosine Re-ID + 2-hit confirmation preventing identity swaps with background colleagues), `StreakGate` hysteresis counter, and `SessionTracker` (`PRESENT`/`ABSENT` intervals, `events.jsonl`, `alerts_log.csv`, `session_summary.json`). |
| `screenguard/geometry.py` | Stateless geometry utilities: IoU, Stage 2 spatial rules (`DESK REST`, `EAR CALL`), `224×224` 35%-padded Stage 3 crops, `14-D` pose kinematic feature vector, primary-person matching, and **Forearm-Segment Smartwatch Rescue** (reclassifies tiny square smartwatch boxes pinned on the wrist→forearm strap). |
| `screenguard/recorder.py` | Draws the 4-class annotated HUD overlay (faces, active/passive phones, cyan watches, magenta earbuds, optional pose/MLP panel) and manages full session MP4 recording, pre/post-roll alert clips, and independent per-alert-type snapshot cooldowns. |

### Pure-ONNX Models (`server/models/`, flat — shared with face_worker, camera_worker and served to PCs by the API)
| File | Size | Input → Output Shape | Purpose |
| :--- | :---: | :--- | :--- |
| `../models/detector_model.onnx` | `222.9 MB` | `[1, 3, 640, 640]` → `[1, 8, 8400]` | Unified 4-class `YOLO26x v3.1` detector (`0: face`, `1: phone`, `2: wristwatch`, `3: earbuds`). |
| `../models/fusion_model.onnx` | `111.9 MB` | `image [B, 3, 224, 224]`, `kinematics [B, 14]` → `logit [B]` | `ConvNeXt-Tiny` + `14-D` Pose MLP classifier deciding if a detected phone is actively capturing the screen vs. passive use. |
| `../models/fusion_config.json` | `1.2 KB` | JSON metadata | Exact `kin_mean`, `kin_std`, `kin_features`, `crop_size`, and `optimal_threshold` required by `fusion_model.onnx`. |
| `../models/pose_model.onnx` | `11.7 MB` | `[1, 3, 480, 480]` → `[1, 56, 4725]` | 17-keypoint COCO pose estimator supplying wrist/elbow/shoulder/head keypoints for Stage 3 MLP, forearm smartwatch rescue, and `P01` wrist-zoom. |
| `../models/mouse_model.onnx` | `10.7 MB` | `[1, 3, 480, 480]` → `[1, 84, 4725]` | Pretrained COCO 80-class detector run **only on frames where Stage 1 detects a phone** (`0 ms` idle cost) to veto computer mice (`class 64`) as `SAFE: MOUSE`. |
| `../models/yunet.onnx` | `0.23 MB` | `[1, 3, 360, 640]` (fixed) | OpenCV YuNet face + 5-landmark detector for face alignment & `P01` tracking. |
| `../models/sface_model.onnx` | `38.7 MB` | Aligned `112×112` → `128-D` | OpenCV SFace 128-D face embedding model for `P01` primary operator Re-ID. |

---

## 3. Quick Setup & Verification (1 Minute)

```bash
cd server/phone_worker
pip install -r requirements.txt

# On machines with an NVIDIA CUDA GPU, use onnxruntime-gpu for ~10-15 FPS:
# pip uninstall -y onnxruntime && pip install onnxruntime-gpu>=1.17.0

# Verify all 6 ONNX models, telemetry JSON schema, & zero PyTorch dependency:
python smoke_test.py
```

Expected output:
```text
  [OK] Pure ONNX Runtime confirmed (torch & ultralytics NOT imported!)
  [OK] Engine process_frame() -> backend=onnx | device=cuda:0 (or cpu) | model=detector_model.onnx
ALL PURE-ONNX SMOKE TESTS PASSED! Ready for developer integration.
```

---

## 4. Integration Guide (Choose One Pattern)

### Pattern A — Direct Python SDK (In-Process, Lowest Latency)
Best when your host application is written in Python (PyQt, PySide, Tkinter, FastAPI, Django, Flask):

```python
import cv2
from screenguard import ScreenGuardEngine

def on_event(ev: dict) -> None:
    # Fires on: SESSION_START, PERSON_ENTER, PERSON_RETURN, PERSON_ABSENT,
    #           PHONE_CAPTURE_ALERT, WRISTWATCH_ALERT, EARBUDS_ALERT, SESSION_END
    print(f"[{ev['timestamp']}] {ev['event']} ->", ev)

engine = ScreenGuardEngine(
    config_path="config.yaml",
    output_dir="outputs/sessions",   # Optional override
    device_override="auto",          # "auto", "cuda", or "cpu"
    on_event=on_event,
)

# Optional: disable MP4 recording or overlay if your host app handles its own UI/storage
# engine.recorder.record_session = False
# engine.show_pose_overlay = False

cap = cv2.VideoCapture(0)
try:
    while True:
        ok, frame_bgr = cap.read()
        if not ok:
            continue

        annotated_bgr, status = engine.process_frame(frame_bgr)

        if status["phone_alert_active"]:
            print("PHONE CAPTURE ALERT! prob =", status["capture_prob"])
        if status["watch_alert_active"]:
            print("WRISTWATCH ALERT! conf =", status["watch_max_conf"])
        if status["earbuds_alert_active"]:
            print("EARBUDS ALERT! conf =", status["earbuds_max_conf"])

        cv2.imshow("Host App", annotated_bgr)
        if cv2.waitKey(1) & 0xFF == ord("q"):
            break
finally:
    cap.release()
    summary = engine.close()  # MUST call close() to flush MP4s, CSVs, and session_summary.json
    print("Session finished:", summary)
```

---

### Pattern B — Local REST + WebSocket Microservice (Electron, C#/.NET, React, Java, Node.js)
Runs strictly on loopback **`127.0.0.1:8765`** (100% offline).

#### Start the Server
```bash
# Mode 1 (Recommended when existing app already owns the webcam):
set SCREENGUARD_OWN_CAMERA=0
python api_server.py

# Mode 2 (Let ScreenGuard own the webcam and serve annotated MJPEG on /stream):
set SCREENGUARD_OWN_CAMERA=1
python api_server.py
```

#### Endpoint Reference
| Method | Endpoint | Request | Response |
| :---: | :--- | :--- | :--- |
| `GET` | `/health` | — | `{ok, version, backend, stage1_model, device, classes}` |
| `GET` | `/status` | — | Latest frame telemetry JSON |
| `POST` | `/analyze_frame` | `multipart/form-data` (`file`: JPEG/PNG bytes) | Frame telemetry JSON (schema in Section 5) |
| `GET` | `/stream` | — | Annotated MJPEG stream (`<img src="http://127.0.0.1:8765/stream" />`) |
| `WS` | `/ws/events` | — | Real-time JSON push events (catalog in Section 6) |
| `POST` | `/session/reset` | — | Resets primary face `P01` lock (next foreground face enrolls) |
| `POST` | `/config/alerts` | JSON patch (`watch_enabled`, `earbuds_enabled`, `wrist_zoom`, `mouse_veto`, `phone_threshold`, `watch_conf`, `earbuds_conf`) | `{ok: true, config: {...}}` |

#### Example JavaScript / Electron / Node Client
```javascript
// 1. Subscribe to real-time proctoring alerts & presence transitions
const ws = new WebSocket("ws://127.0.0.1:8765/ws/events");
ws.onmessage = (msg) => {
  const ev = JSON.parse(msg.data);
  if (["PHONE_CAPTURE_ALERT", "WRISTWATCH_ALERT", "EARBUDS_ALERT"].includes(ev.event)) {
    console.warn("PROCTORING ALERT:", ev.alert_type, "score:", ev.score, "snapshot:", ev.snapshot_file);
  }
};

// 2. Send a webcam frame (Canvas Blob) from your existing app every 100-200ms
async function sendFrame(jpegBlob) {
  const fd = new FormData();
  fd.append("file", jpegBlob, "frame.jpg");
  const res = await fetch("http://127.0.0.1:8765/analyze_frame", { method: "POST", body: fd });
  const status = await res.json();
  return status; // { session_state, alert_active, active_alerts, detections, ... }
}

// 3. Toggle policies dynamically at runtime
await fetch("http://127.0.0.1:8765/config/alerts", {
  method: "POST",
  headers: { "Content-Type": "application/json" },
  body: JSON.stringify({ watch_enabled: true, earbuds_enabled: true, watch_conf: 0.20 }),
});
```

---

### Pattern C — Standalone CLI Launcher
```bash
python run_live.py --print-events
python run_live.py --headless --print-events --camera 0
python run_live.py --no-watch --no-earbuds   # Phone + Face only mode
```
**Live Keyboard Controls:** `[Q]`/`[ESC]` Quit & save | `[E]` Re-enroll `P01` | `[P]` Pose/MLP HUD | `[W]` Watch alerts | `[B]` Earbuds alerts | `[Z]` Wrist-Zoom | `[S]` Snapshots | `[V]` Video rec | `[` / `]` Phone `tau` | `-` / `=` Watch conf.

---

## 5. Telemetry JSON Schema (`process_frame` / `/status` / `/analyze_frame`)

```json
{
  "pipeline": "ScreenGuard v3.1",
  "stage1_model": "detector_model.onnx",
  "timestamp": "2026-12-03T15:30:12",
  "session_state": "PRESENT",
  "primary_id": "P01",
  "primary_enrolled": true,
  "front_time_s": 142.5,
  "front_time_hms": "02m23s",
  "present_total_s": 145.0,
  "absent_total_s": 1.2,
  "alert_active": true,
  "active_alerts": ["PHONE", "WATCH"],
  "phone_alert_active": true,
  "watch_alert_active": true,
  "earbuds_alert_active": false,
  "capture_prob": 0.9124,
  "watch_max_conf": 0.6412,
  "earbuds_max_conf": 0.0,
  "alert_threshold": 0.5,
  "num_faces": 1,
  "num_mobiles": 1,
  "num_watches": 1,
  "num_earbuds": 0,
  "detections": [
    {"class_name": "face", "conf": 0.9312, "bbox_xyxy": [520.1, 140.4, 672.8, 342.0], "person_id": "P01", "is_primary": true},
    {"class_name": "phone", "conf": 0.8145, "bbox_xyxy": [702.0, 290.5, 810.2, 468.1], "status": "ACTIVE", "label": "ACTIVE p=0.91", "capture_prob": 0.9124},
    {"class_name": "wristwatch", "conf": 0.6412, "bbox_xyxy": [512.0, 448.0, 566.5, 514.2]}
  ],
  "fps": 11.4,
  "snapshots_saved": ["alert_wristwatch_P01_front02m23s_153012_s0.64.jpg"],
  "snapshot_saved": "alert_wristwatch_P01_front02m23s_153012_s0.64.jpg",
  "active_clip": "alert_clip_phone-watch_P01_front02m23s_153010.mp4",
  "session_dir": ".../outputs/sessions/session_20261203_152745"
}
```

---

## 6. Event Stream Catalog (`events.jsonl` & `WS /ws/events`)

| `event` Value | When Fired | Key Fields |
| :--- | :--- | :--- |
| `SESSION_START` | Engine initialized | `pipeline`, `session_dir` |
| `PERSON_ENTER` | Primary operator `P01` first enrolls | `person_id`, `front_s` |
| `PERSON_ABSENT` | `P01` missing longer than `absent_grace_s` (`1.5s`) | `person_id` |
| `PERSON_RETURN` | `P01` returns & passes SFace Re-ID | `person_id`, `front_s` |
| `PHONE_CAPTURE_ALERT` | Active screen capture (`3/3` streak) | `alert_type: "PHONE_CAPTURE"`, `score`, `person_id`, `person_front_s`, `snapshot_file`, `clip_file` |
| `WRISTWATCH_ALERT` | Wristwatch/smartwatch (`2/2` streak) | `alert_type: "WRISTWATCH"`, `score`, `person_id`, `person_front_s`, `snapshot_file`, `clip_file` |
| `EARBUDS_ALERT` | AirPods/wired earphones (`3/3` streak) | `alert_type: "EARBUDS"`, `score`, `person_id`, `person_front_s`, `snapshot_file`, `clip_file` |
| `SESSION_END` | `engine.close()` called | Full `session_summary.json` including `alerts_by_type` |

---

## 7. Upgrading From Existing v1 Handover (`screenguard_handover` → `v3.1`)

If your app already integrates v1 `screenguard_handover`, upgrading to v3.1 is **drop-in backwards-compatible**:
1. **Unchanged APIs:** `ScreenGuardEngine(config_path, output_dir, on_event)`, `process_frame(frame_bgr)`, `reset_primary()`, `close()`, plus `GET /status`, `POST /analyze_frame`, `GET /stream`, `WS /ws/events`, `POST /session/reset` all keep their exact v1 signatures and fields (`session_state`, `primary_id`, `alert_active`, `capture_prob`, `snapshot_saved`).
2. **New Additions to Read:**
   - Read `status["active_alerts"]` (`["PHONE", "WATCH", "EARBUDS"]`) or `phone_alert_active` / `watch_alert_active` / `earbuds_alert_active` to display distinct badges/policies per gadget.
   - Read `status["detections"]` if your host UI renders custom bounding boxes instead of using `annotated_bgr`.
   - Listen for `PHONE_CAPTURE_ALERT`, `WRISTWATCH_ALERT`, and `EARBUDS_ALERT` in `/ws/events` (replaces v1's single `CAPTURE_ALERT`).
   - Use `POST /config/alerts` (or `engine.update_alert_config(...)`) to toggle individual gadget policies per exam/session.
3. **Lighter Deployment:** Removed the `228 MB` `yolo11x.onnx` COCO fallback (replaced by unified `YOLO26x v3.1` + tiny `10.7 MB` on-demand Mouse Veto) and removed all PyTorch/Ultralytics runtime dependencies.

---

## 8. Session Artifacts & Configuration Tuning

### Automatic Output Files (`outputs/sessions/session_<YYYYMMDD_HHMMSS>/`)
- `session_summary.json` — total `PRESENT`/`ABSENT` time, `P01` front time, `alerts_by_type` counts.
- `alerts_log.csv` — chronological alert table (`timestamp, alert_type, person_id, person_front_s, score, snapshot_file, clip_file`).
- `session_segments.csv` — `PRESENT` / `ABSENT` intervals.
- `events.jsonl` — append-only real-time event stream.
- `alerts/*.jpg` — annotated evidence snapshots (3-second cooldown per alert type).
- `clips/*.mp4` — pre-roll (`15` frames) + alert + post-roll (`15` frames) video clips.
- `session_recording.mp4` — full session video (set `recording.record_session: false` in `config.yaml` to disable).

### Tuning & Troubleshooting
- **GPU Acceleration:** Install `onnxruntime-gpu>=1.17.0` (with CUDA 11.8/12.x + cuDNN) for `~10–15 FPS` on GTX 1650 or faster. On CPU-only machines (`onnxruntime`), set `detection.watch_wrist_zoom: false` and `recording.show_pose_overlay: false` to maximize FPS.
- **Too many / too few watch alerts:** Adjust `detection.class_conf.wristwatch` (`0.20` default; raise to `0.28` for stricter precision, lower to `0.17` for distant desks).
- **Too many / too few earbuds alerts:** Adjust `detection.class_conf.earbuds` (`0.25` default).
- **Host app owns webcam (Windows `VideoCapture` busy):** Always run `api_server.py` with `SCREENGUARD_OWN_CAMERA=0` and push frames to `POST /analyze_frame`.
