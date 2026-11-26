# ScreenGuard — Deployment, Integration & Operations Guide

Self-contained, **100% offline-capable** real-time pipeline for **Unauthorized Screen Capture Detection** paired with **Locked Primary Face Identity & Session Time Tracking**.

Designed for direct handover to engineering/integration teams: **zero Jupyter notebooks, zero training datasets, zero hardcoded workspace paths, and zero internet calls at runtime.**

See [docs/architecture_diagram.md](docs/architecture_diagram.md) for the full visual data-flow diagram.

---

## Table of Contents
1. [System Capabilities](#1-system-capabilities)
2. [Package Contents & Bundled Models](#2-package-contents--bundled-models)
3. [Environment & Offline Installation (No Internet PC)](#3-environment--offline-installation-no-internet-pc)
4. [Quick Start — Standalone Live Verification](#4-quick-start--standalone-live-verification)
5. [Host Application Integration (3 Modes)](#5-host-application-integration-3-modes)
6. [Data Contracts & JSON Schemas](#6-data-contracts--json-schemas)
7. [Session Output Structure & Audit Logs](#7-session-output-structure--audit-logs)
8. [Configuration Reference (`config.yaml`)](#8-configuration-reference-configyaml)
9. [Optional ONNX Runtime Export (`export_onnx.py`)](#9-optional-onnx-runtime-export-export_onnxpy)
10. [Troubleshooting](#10-troubleshooting)

---

## 1. System Capabilities

Every webcam frame (`raw_frame`) is processed by two parallel real-time pipelines inside `ScreenGuardEngine`:

1. **Primary Face ID & Session Presence/Absence Tracker (`YuNet` + `SFace 128-D`):**
   - Automatically enrolls the initial foreground operator (`P01`) sitting in front of the camera (`face_height / frame_height >= 0.14`).
   - Tracks **`front_time_s`** exclusively for `P01`.
   - Other people or coworkers in the background are ignored (`OTHER`, no timer, never promoted to `P01`).
   - When `P01` leaves the camera (`> 1.5s` grace), state transitions to `ABSENT` and accumulates `absent_total_s`.
   - When a person returns, their 5-landmark-aligned **`SFace`** vector (`cosine >= 0.34`) must match `P01` before the `PRESENT` session and `front_time_s` resume.
2. **3-Stage Screen Capture Detection (`Stage 1 -> Stage 2 -> Stage 3`):**
   - **Stage 1:** Detects `face`, `mobile` boxes (`stage1_yolo_best.pt` + optional COCO `yolo11x.pt` class `67`) and `17` upper-body pose keypoints (`yolo11n-pose.pt`).
   - **Stage 2 (Zero-Compute Spatial Filter):** Immediately clears obvious safe positions (`SAFE: DESK REST`, `SAFE: EAR CALL`) before running ConvNeXt.
   - **Stage 3 (`DualBranchFusionNet`):** Classifies remaining candidates using a `35%`-expanded `224x224` visual crop (`ConvNeXt-Tiny`) fused with a standardized `14-D` isotropic pose kinematic vector (`kin_mlp`).
   - **Temporal Hysteresis:** Requires `3` consecutive positive frames (`p >= 0.50`) to raise `ALERT: CAPTURE!`, then archives pre/post-buffered `.mp4` clips and snapshots stamped with `P01` and `Front:` duration.

---

## 2. Package Contents & Bundled Models

```text
screenguard_handover/
├── README.md                              # This complete handover & setup guide
├── config.yaml                            # Relative-path configuration, thresholds, camera & server settings
├── requirements.txt                       # Python dependencies
├── start_live.bat                         # One-click Windows standalone launcher
├── run_live.py                            # CLI runner (--headless, --camera, --backend, --print-events)
├── api_server.py                          # Local 127.0.0.1:8765 FastAPI REST + WebSocket microservice
├── export_onnx.py                         # Exports Stage 1, Pose, COCO & Stage 3 to ONNX + verifies parity
├── docs/
│   └── architecture_diagram.md            # Mermaid end-to-end architecture flowchart
├── models/                                # All PyTorch & pre-exported ONNX weights bundled locally
│   ├── stage1_yolo_best.pt                # 38.64 MB — Fine-tuned YOLO11m (0: face, 1: phone)
│   ├── stage3_fusion_best.pt              # 106.64 MB — Trained DualBranchFusionNet (ConvNeXt-Tiny + 14-D MLP)
│   ├── yolo11n-pose.pt                    # 5.97 MB — COCO 17-keypoint upper-body pose estimator
│   ├── yolo11x.pt                         # 109.33 MB — Pretrained COCO fallback (class 67: cell phone)
│   ├── face_detection_yunet_2023mar.onnx  # 0.22 MB — YuNet face + 5-landmark detector
│   ├── face_recognition_sface_2021dec.onnx# 36.90 MB — SFace 128-D facial identity recognizer
│   └── onnx/                              # Pre-exported ONNX graphs & runtime metadata
│       ├── stage1_yolo_best.onnx          # 76.71 MB — ONNX Stage 1 detector (imgsz=640)
│       ├── yolo11n-pose.onnx              # 11.19 MB — ONNX pose estimator (imgsz=480, 17 keypoints)
│       ├── yolo11x.onnx                   # 217.49 MB — ONNX COCO fallback (imgsz=640, class 67 phone)
│       ├── stage3_fusion.onnx             # 106.67 MB — ONNX DualBranchFusionNet (diff 4.77e-07 vs PT)
│       └── stage3_config.json             # Feature names, kin_mean/kin_std, tau*, crop config
└── screenguard/                           # Importable Python SDK package
    ├── __init__.py                        # Public package exports (ScreenGuardEngine, load_config)
    ├── config.py                          # YAML loader resolving all paths relative to package root
    ├── geometry.py                        # Bounding-box math, Stage 2 heuristics, 224x224 crop, 14-D kinematics
    ├── face_session.py                    # YuNet+SFace FaceIdentityDetector, PrimaryFaceTracker, SessionTracker
    ├── capture_detector.py                # Stage 1-3 CapturePipeline (PyTorch + ONNX Runtime backends)
    ├── recorder.py                        # HUD renderer, MP4 session writer, pre/post alert clips, snapshots
    └── engine.py                          # Unified ScreenGuardEngine orchestrator
```

### Detailed File-by-File Use Cases
| File | Role / Use Case | When Used |
|---|---|---|
| `README.md` | Full installation, integration, schema, and operations manual | Developer onboarding & target-PC setup |
| `config.yaml` | Central configuration (`backend`, `device`, thresholds, camera, recording, server) | Loaded at startup; edit to tune behavior without code changes |
| `requirements.txt` | Pinned Python runtime dependencies (`torch`, `ultralytics`, `opencv`, `fastapi`) | Used with `pip install` or `pip download` for offline wheels |
| `start_live.bat` | One-click Windows launcher running `run_live.py --config config.yaml` | Quick standalone desktop launch/verification |
| `run_live.py` | Standalone CLI runner supporting `--headless`, `--camera`, `--backend`, `--print-events` | Standalone monitoring or headless child-process sidecar |
| `api_server.py` | Localhost `127.0.0.1:8765` FastAPI REST + WebSocket server (`/analyze_frame`, `/ws/events`, `/status`, `/stream`) | Host-app integration from C#/.NET, Electron, Node, Java, or Web |
| `export_onnx.py` | Converts `.pt` models to `models/onnx/*.onnx` + `stage3_config.json` and checks numerical parity | Run once during build if updating `.pt` weights before ONNX deploy |
| `docs/architecture_diagram.md` | End-to-end Mermaid flowchart linking Identity + Detection + Recording | Architecture review & dev-team onboarding |
| `screenguard/__init__.py` | Exports `ScreenGuardEngine` and `load_config` cleanly at package level | Imported via `from screenguard import ScreenGuardEngine` |
| `screenguard/config.py` | Loads YAML and converts all relative model/output paths to absolute paths | Called automatically at `ScreenGuardEngine` / server startup |
| `screenguard/geometry.py` | Pure math helpers: IoU, NMS merge, Stage 2 (`DESK REST`/`EAR CALL`), `224×224` crop, `14-D` pose vector | Runs on every frame inside `capture_detector.py` and `recorder.py` |
| `screenguard/face_session.py` | Enrolls & tracks `P01` (`YuNet` + `SFace`), tracks `PRESENT`/`ABSENT` durations, writes CSV/JSON/JSONL logs | Runs on every frame for identity locking & session auditing |
| `screenguard/capture_detector.py` | Auto-selects GPU ONNX / GPU PyTorch / CPU ONNX, runs Stage 1 + Pose + Stage 2 + Stage 3 `DualBranchFusionNet` | Runs per-frame phone detection & capture probability scoring |
| `screenguard/recorder.py` | Draws HUD/boxes/`14-D` MLP overlay, writes `session_recording.mp4`, `15`-frame pre/post alert clips, snapshots | Runs per-frame for visual preview and evidence archiving |
| `screenguard/engine.py` | Ties face tracking, Stage 1–3 inference, 3-frame hysteresis, and recording into `process_frame()` & `run_webcam()` | Main programmatic API for SDK, CLI, and FastAPI server |
| `models/*.pt` | Bundled PyTorch/Ultralytics weights (`stage1_yolo_best`, `stage3_fusion_best`, `yolo11n-pose`, `yolo11x`) | Active when `backend: "pt"` (or `"auto"` on CUDA Torch without `onnxruntime-gpu`) |
| `models/face_*.onnx` | OpenCV Zoo `YuNet` (`0.22 MB`) & `SFace` (`36.90 MB`) facial identity models | Always active for Face ID (`P01`) locking & returning Re-ID |
| `models/onnx/*` | Pre-exported ONNX graphs (`stage1_yolo_best`, `yolo11n-pose`, `yolo11x`, `stage3_fusion` + `stage3_config.json`) | Active when `backend: "onnx"` (or `"auto"` with `onnxruntime-gpu` or CPU-only) |

---

## 3. Environment & Offline Installation (No Internet PC)

### Hardware & OS Requirements
- **OS:** Windows 10/11 x64 (or Linux x64 — adjust webcam index/backend automatically handled in `engine.py`).
- **Python:** Python `3.10` or `3.11` (`3.11` recommended).
- **Compute:** NVIDIA GPU with CUDA recommended (`~4.5–7 FPS` measured on GTX 1650 `4 GB`; higher on RTX GPUs). CPU-only works but runs significantly slower while `use_coco_fallback: true` (`yolo11x.pt`).

### Option A — Setup on an Internet-Connected Machine (or creating an Offline Wheelhouse)
1. Create and activate a virtual environment:
   ```bat
   cd screenguard_handover
   python -m venv .venv
   .venv\Scripts\activate
   ```
2. Install **CUDA PyTorch** (if the target PC has an NVIDIA GPU; match CUDA driver e.g. `cu118` or `cu121`):
   ```bat
   pip install torch torchvision --index-url https://download.pytorch.org/whl/cu118
   ```
3. Install runtime packages:
   ```bat
   pip install -r requirements.txt
   ```

### Option B — Transferring to a 100% Offline (Air-Gapped) Target PC
1. On a **connected machine matching the target OS & Python version** (e.g., Windows x64 + Python 3.11):
   ```bat
   mkdir wheels
   pip download torch torchvision --index-url https://download.pytorch.org/whl/cu118 -d wheels
   pip download -r requirements.txt -d wheels
   ```
   *(Optional if exporting/running pure ONNX Runtime on the offline PC: also run `pip download onnx onnxruntime-gpu -d wheels`, or `onnxruntime` for CPU-only.)*
2. Copy the entire `screenguard_handover/` folder (including `wheels/`) onto the offline target PC.
3. On the **offline target PC**, create a venv (or use target system Python) and install offline:
   ```bat
   cd screenguard_handover
   python -m venv .venv
   .venv\Scripts\activate
   pip install --no-index --find-links=wheels torch torchvision -r requirements.txt
   ```

> **Note on `torchvision::nms` CUDA mismatch:** Some Windows CUDA builds install a CPU `torchvision` wheel alongside CUDA `torch`. `screenguard/capture_detector.py` includes `_install_torchvision_cuda_nms_shim()` automatically so YOLO inference still runs at full GPU speed without errors.

---

## 4. Quick Start — Standalone Live Verification

Verify everything works on the target PC before integrating:

```bat
start_live.bat
```
Or via Python with CLI flags:
```bat
python run_live.py --config config.yaml --camera 0 --print-events
```

### CLI Arguments (`run_live.py`)
| Flag | Default | Description |
|---|---|---|
| `--config` | `config.yaml` | Path to YAML configuration |
| `--camera` | `config.yaml` (`0`) | Override webcam device index (`0`, `1`, ...) |
| `--backend` | `auto` | Force `auto`, `pt` (PyTorch), or `onnx` (ONNX Runtime) |
| `--output-dir` | `outputs/sessions` | Override where session folders are written |
| `--headless` | `False` | Run without OpenCV GUI window (background/sidecar mode) |
| `--print-events` | `False` | Print JSON session & alert events to `stdout` in real time |

### Live Window Keyboard Controls (when UI is open)
| Key | Action |
|---|---|
| `Q` or `ESC` | Quit cleanly, finalize `.mp4` files, and write `session_segments.csv`, `alerts_log.csv`, and `session_summary.json` |
| `E` | Reset Primary Face enrollment (`P01`) so the next foreground face locks as `P01` |
| `R` | Cycle Stage 1 inference resolution (`640` → `960` → `1280`) |
| `M` | Toggle COCO `cell phone` + Pose face fallback (`ON` / `OFF`) |
| `P` | Toggle Pose skeleton keypoints & live `MLP 14-D Inputs` debug panel (`ON` / `OFF`) |
| `S` | Toggle saving alert `.jpg` snapshots (`ON` / `OFF`) |
| `V` | Toggle full session `.mp4` recording (`REC` / `OFF`) |
| `[` / `]` | Lower / raise Stage 3 alert threshold `tau` by `0.05` live |

---

## 5. Host Application Integration (3 Modes)

Choose the mode that matches the existing software architecture.

### Mode A — Direct Python SDK (Existing software is Python)
Embed `ScreenGuardEngine` directly into your existing frame loop or background thread:

```python
import cv2
from screenguard import ScreenGuardEngine

def handle_event(event: dict) -> None:
    # Events: SESSION_START, PERSON_ENTER, PERSON_ABSENT, PERSON_RETURN, CAPTURE_ALERT, SESSION_END
    print("EVENT:", event)

engine = ScreenGuardEngine(config_path="config.yaml", on_event=handle_event)

cap = cv2.VideoCapture(0)
try:
    while True:
        ok, frame_bgr = cap.read()
        if not ok:
            break
        annotated_frame, status = engine.process_frame(frame_bgr)
        if status["alert_active"]:
            print(f"CAPTURE ALERT! P01 front={status['front_time_hms']} prob={status['capture_prob']}")
finally:
    cap.release()
    summary = engine.close()
    print("Saved session summary:", summary)
```

- **Thread safety:** Call `process_frame()` and `close()` from a single worker thread (or protect with a lock as shown in `api_server.py`).
- **Reset Primary Operator:** Call `engine.reset_primary()`.

---

### Mode B — Localhost REST + WebSocket Service (`api_server.py` on `127.0.0.1:8765`)
Recommended when the existing system is written in **C#/.NET, Electron, Node.js, Java, Go, or a local web UI**. Binds strictly to `127.0.0.1` (no external network / no internet).

> **Important Windows Webcam Rule:** On Windows, **only one process can open camera index `0` at a time**.
> - If the **host app already opens the webcam**, leave `SCREENGUARD_OWN_CAMERA=0` and push frames to `POST /analyze_frame`.
> - If **ScreenGuard should open the webcam**, set `SCREENGUARD_OWN_CAMERA=1`.

**Start server (Host App owns webcam):**
```bat
uvicorn api_server:app --host 127.0.0.1 --port 8765
```

**Start server (ScreenGuard owns webcam `0`):**
```bat
set SCREENGUARD_OWN_CAMERA=1
uvicorn api_server:app --host 127.0.0.1 --port 8765
```

#### API Endpoints (`http://127.0.0.1:8765`)
| Method / Protocol | Path | Purpose |
|---|---|---|
| `GET` | `/status` | Returns the latest `status` JSON object |
| `POST` | `/analyze_frame` | Multipart `file` upload (JPEG/PNG frame bytes) → processes frame and returns `status` JSON |
| `POST` | `/session/reset` | Clears current `P01` lock so next foreground face enrolls as `P01` |
| `GET` | `/stream` | Live `multipart/x-mixed-replace` MJPEG stream of annotated frames |
| `WS` | `/ws/events` | Real-time WebSocket JSON push on `PERSON_ENTER`, `PERSON_ABSENT`, `PERSON_RETURN`, `CAPTURE_ALERT`, `SESSION_END` |

**Example C# / HTTP client push (`POST /analyze_frame`):**
```python
# Equivalent Python test client pushing a frame to localhost API
import requests
with open("frame.jpg", "rb") as f:
    r = requests.post("http://127.0.0.1:8765/analyze_frame", files={"file": ("frame.jpg", f, "image/jpeg")})
print(r.json())
```

---

### Mode C — Headless Subprocess Sidecar (Zero Code Coupling)
Launch `run_live.py` as a managed child process from any host application and read live events from `stdout` or `outputs/sessions/session_<TS>/events.jsonl`:

```bat
python run_live.py --headless --print-events
```

---

## 6. Data Contracts & JSON Schemas

### Per-Frame `status` JSON (Returned by `process_frame`, `GET /status`, `POST /analyze_frame`)
```json
{
  "timestamp": "2026-11-17T13:17:40",
  "backend": "pt",
  "session_state": "PRESENT",
  "primary_id": "P01",
  "primary_enrolled": true,
  "front_time_s": 84.2,
  "front_time_hms": "01m24s",
  "present_total_s": 84.2,
  "absent_total_s": 12.0,
  "alert_active": true,
  "capture_prob": 0.9028,
  "alert_threshold": 0.5,
  "num_faces": 1,
  "num_mobiles": 2,
  "fps": 5.8,
  "snapshot_saved": "alert_P01_front01m24s_131740_p0.90.jpg",
  "active_clip": "alert_clip_P01_front01m24s_131740.mp4",
  "session_dir": "C:\\...\\outputs\\sessions\\session_20261117_131616"
}
```

### Real-Time Event Objects (`events.jsonl`, `WS /ws/events`, `on_event`)
- `SESSION_START`: `{"timestamp": "...", "event": "SESSION_START", "session_dir": "..."}`
- `PERSON_ENTER` / `PERSON_RETURN`: `{"timestamp": "...", "event": "PERSON_RETURN", "person_id": "P01", "front_s": 84.2}`
- `PERSON_ABSENT`: `{"timestamp": "...", "event": "PERSON_ABSENT", "person_id": "P01"}`
- `CAPTURE_ALERT`:
  ```json
  {
    "timestamp": "2026-11-17T13:17:40",
    "event": "CAPTURE_ALERT",
    "person_id": "P01",
    "person_front_s": 84.2,
    "person_front_hms": "01m24s",
    "absent_total_s": 12.0,
    "capture_prob": 0.9028,
    "snapshot_file": "alert_P01_front01m24s_131740_p0.90.jpg",
    "clip_file": "alert_clip_P01_front01m24s_131740.mp4"
  }
  ```
- `SESSION_END`: Identical to `session_summary.json`.

---

## 7. Session Output Structure & Audit Logs

Each run creates one timestamped folder under `outputs/sessions/`:

```text
outputs/sessions/session_20261117_131616/
├── session_recording.mp4                               # Full annotated session video (when record_session=true)
├── events.jsonl                                        # Real-time append-only JSON event log
├── alerts_log.csv                                      # Saved alert snapshots & clips with P01 front_s
├── session_segments.csv                                # Every PRESENT/ABSENT interval with start/end/duration
├── session_summary.json                                # Final totals on exit
├── alerts/
│   └── alert_P01_front01m24s_131740_p0.90.jpg          # Stamped HUD snapshot (rate-limited every 3.0s)
└── clips/
    └── alert_clip_P01_front01m24s_131740.mp4           # 15 pre-roll + alert + 15 post-roll frames
```

- **`session_segments.csv` columns:** `state`, `person_id`, `start_time`, `end_time`, `duration_s`, `duration_hms`
- **`alerts_log.csv` columns:** `timestamp`, `person_id`, `person_front_s`, `person_front_hms`, `absent_total_s`, `capture_prob`, `snapshot_file`, `clip_file`

---

## 8. Configuration Reference (`config.yaml`)

| Section | Key | Default | Meaning / Tuning |
|---|---|---|---|
| Root | `backend` | `"auto"` | `"auto"` uses ONNX GPU if `onnxruntime-gpu` is installed, else PyTorch CUDA if available, else ONNX CPU; or force `"pt"` / `"onnx"` |
| Root | `device` | `"auto"` | `"auto"`, `"cuda:0"`, or `"cpu"` |
| `camera` | `index`, `width`, `height`, `fps` | `0`, `1280`, `720`, `30` | Webcam hardware settings |
| `detection` | `use_coco_fallback` | `true` | Merges COCO `cell phone` (`yolo11x`) with Stage 1; set `false` for higher FPS if Stage 1 alone suffices |
| `detection` | `stage1_conf`, `coco_phone_conf` | `0.20`, `0.25` | Detection confidence cutoffs |
| `detection` | `stage1_imgsz`, `pose_imgsz` | `640`, `480` | YOLO input sizes (`640`/`960`/`1280` for Stage 1) |
| `alerts` | `threshold` | `0.50` | Minimum Stage 3 capture probability (`tau`) to count as active capture |
| `alerts` | `streak_on`, `streak_off` | `3`, `3` | Consecutive frames required to trigger / clear alert |
| `alerts` | `snapshot_cooldown_s`, `save_snapshots` | `3.0`, `true` | Minimum seconds between saved `.jpg` alert snapshots |
| `face_session` | `yunet_input_size`, `yunet_score_thresh` | `[640, 360]`, `0.60` | YuNet face detector speed vs recall |
| `face_session` | `primary_min_h_frac` | `0.14` | Minimum face height relative to frame height to enroll `P01` (filters distant coworkers) |
| `face_session` | `absent_grace_s` | `1.5` | Seconds `P01` must be missing before closing `PRESENT` and entering `ABSENT` |
| `face_session` | `reid_sim_thresh` | `0.34` | `SFace` cosine similarity threshold (`0.39–0.78` same person vs `0.03–0.19` different person) |
| `face_session` | `embed_every_n_frames`, `max_track_miss` | `3`, `3` | Active `SFace` re-verification cadence & spatial drop tolerance |
| `recording` | `output_dir`, `record_session`, `record_fps` | `"outputs/sessions"`, `true`, `10.0` | Video output directory, recording toggle, playback FPS |
| `recording` | `pre_roll_frames`, `post_roll_frames` | `15`, `15` | Pre-alert and post-alert clip frame buffers |
| `server` | `host`, `port` | `"127.0.0.1"`, `8765` | Localhost API bind settings |

---

## 9. Optional ONNX Runtime Export (`export_onnx.py`)

If you want the target PC to run **pure ONNX Runtime** (`onnxruntime-gpu` or `onnxruntime` CPU, eliminating PyTorch & Ultralytics runtime dependencies):

1. Install export/runtime packages on a build machine:
   ```bat
   pip install onnx onnxruntime-gpu onnxslim
   ```
   *(Use `onnxruntime` on CPU-only PCs.)*
2. Run the exporter inside `screenguard_handover/`:
   ```bat
   python export_onnx.py
   ```
   This creates `models/onnx/`:
   - `stage1_yolo_best.onnx`
   - `yolo11n-pose.onnx`
   - `yolo11x.onnx`
   - `stage3_fusion.onnx`
   - `stage3_config.json`
3. Verify `Stage 3 PyTorch vs ONNX max abs diff` printed by the script, then run `run_live.py` or `api_server.py` — `backend: "auto"` automatically selects ONNX Runtime.

---

## 10. Troubleshooting

- **Webcam fails to open (`Could not open webcam index 0`):**
  - Ensure no other application (Teams, Zoom, browser, or the host software) is holding camera `0`. Try `--camera 1`, or use **Mode B (`POST /analyze_frame`)** if the host app owns the camera.
- **Wrong person enrolled as `P01` on startup:**
  - Press **`E`** in the live window, or call `POST http://127.0.0.1:8765/session/reset`, or call `engine.reset_primary()` while the primary operator sits centered in front of the webcam.
- **Returning `P01` is not recognized in dim lighting:**
  - Slightly lower `face_session.reid_sim_thresh` in `config.yaml` from `0.34` to `0.30` (keep above `0.22` to reject coworkers).
- **Too many alerts / missed subtle captures:**
  - Tune `alerts.threshold` (`0.45`–`0.65`) or `alerts.streak_on` (`3`–`5`) in `config.yaml`, or adjust live with **`[` / `]`**.
- **Low FPS on a CPU-only PC:**
  - Set `detection.use_coco_fallback: false` in `config.yaml` (skips `yolo11x`) and keep `detection.stage1_imgsz: 640`, or run ONNX Runtime on an NVIDIA GPU PC.
- **Corrupted or unplayable `.mp4` after crash:**
  - Always stop via **`Q` / `ESC`**, `Ctrl+C`, or `engine.close()` so `VideoWriter.release()` finalizes the `.mp4` index. If `mp4v` fails on a stripped Windows image, `open_video_writer` automatically falls back to `XVID` `.avi`.
