# camera_worker — camera attendance

A separate server-side process (not face_worker, not the employee PC). It reads **every camera
in the CCTV module** over RTSP, recognises enrolled employees and reports each detection to the
API. The first detection inside an employee's current shift:

- marks them present on **Time & Attendance → Camera Attendance**, and
- opens their PC's internet. Until then the DLP service lets the PC reach only the API server.

## How it works

1. `GET /api/v1/internal/camera-worker/config` returns the cameras (RTSP URL with the NVR
   login) and the matching settings. It is re-read every `CAMERA_WORKER_REFRESH_SEC` (60), so
   cameras added on `/cctv` are picked up automatically.
2. `GET /api/v1/internal/camera-worker/templates` returns every employee's enrolled buffalo_l
   embeddings (the same ones as Enroll Face). The worker sends `If-None-Match`, so they are
   only downloaded again after an enrollment change.
3. One reader thread per camera keeps only the newest frame. An analysis thread checks each
   camera's newest frame every `CAMERA_FRAME_INTERVAL_MS` (500). Each check is SCRFD
   `det_10g` (input `CAMERA_DET_SIZE`, 960 px) → 5-point align → `w600k_r50` → cosine against
   every template.
4. A face counts as an employee when:
   - the score is at least `CAMERA_MATCH_THRESHOLD` (0.45),
   - it beats every other employee by at least `CAMERA_MATCH_MARGIN` (0.05),
   - the face is at least `CAMERA_MIN_FACE_PX` (40) px, and
   - it matches `CAMERA_CONFIRM_HITS` (2) times within 10 s on the same camera.
5. The worker posts the detection with a snapshot JPEG to `POST …/detections`. The same
   employee on the same camera is reported at most once per `CAMERA_ATTENDANCE_DEDUP_SEC` (60).
   The API pokes that employee's PC over the presence socket, and the PC's gate opens within
   seconds.
6. `POST …/heartbeat` every 15 s sends each camera's state, fps and face count. The web page
   shows this.

## Setup (API host with the GPU)

```bash
cd server/camera_worker
python -m venv .venv && . .venv/Scripts/activate     # Linux: . .venv/bin/activate
pip install -r requirements.txt
python worker.py
```

- **Models:** shared with face_worker (`server/face_worker/models/det_10g.onnx` and
  `w600k_r50.onnx`). If they are missing, run face_worker once to download them.
- **GPU:** recognition does not run on the CPU. At startup the log prints
  `models ready on CUDAExecutionProvider` or `DmlExecutionProvider`. If neither provider
  is installed the process exits.
  - Turing or newer: `pip install onnxruntime-gpu` plus the matching CUDA and cuDNN.
  - Quadro P4000 and other Pascal cards: current `onnxruntime-gpu` (CUDA 12/13) has no
    kernels for them. `pip install onnxruntime-directml` uses that same NVIDIA card.
- **server/.env:**
  - `CAMERA_WORKER_API_KEY` must be set (the same file is read by the API and by the worker).
  - `CAMERA_WORKER_API_URL` defaults to `http://SERVER_HOST:SERVER_PORT`.
- **Stream:** use `CAMERA_WORKER_STREAM=main` (the default). On the lab NVRs the sub stream is
  640×360, where faces are only 8–24 px — too small to recognise. The 4K main stream gives
  55–160 px.
- **Frame reader (FFmpeg):** one `ffmpeg` per camera. It decodes on the GPU
  (`CAMERA_WORKER_HWACCEL=cuda`), drops frames to the analysis
  rate (1000 / `CAMERA_FRAME_INTERVAL_MS` = 2 fps) and hands over full-resolution JPEGs
  (`CAMERA_WORKER_JPEG_Q`=3, `CAMERA_WORKER_MAX_WIDTH`=3840).
  - Raw frames are not used: 12 cameras of raw 4K is more than a pipe can carry. FFmpeg then
    stops reading the socket and the NVR resets the RTSP session about 60 s in.
  - The FFmpeg path comes from `CAMERA_WORKER_FFMPEG`, else `CCTV_FFMPEG_PATH`, else `ffmpeg` on
    PATH. Without FFmpeg the worker falls back to OpenCV, which costs about 1.9 CPU cores per 4K
    stream. On a Quadro P4000, use FFmpeg 7.1.x: FFmpeg 8.1+ Windows builds require driver 610,
    and the last Pascal driver is the 580 branch.
  - Measured with one 4K HEVC camera: ~0.3 core with GPU decode, ~0.55 with software decode.
- **NVR connection limits:** the worker holds one RTSP session per camera. Hikvision NVRs
  refuse extra sessions once their limit is reached. That limit is shared with the Control Room
  live view and the CCTV health sweep, so on a busy NVR some channels may only open their sub
  stream.
- **Credentials:** RTSP passwords never reach the logs or the web. Every FFmpeg error is
  scrubbed to `user:****@` before it is logged or sent in the heartbeat.

## Tuning on the lab NVR

CCTV faces are smaller and seen from above, so scores are lower than the webcam face lock (0.8).
Watch the `seen … score=` log lines:

- Wrong person matched: raise `CAMERA_MATCH_THRESHOLD` or `CAMERA_MATCH_MARGIN`.
- Real employees missed: lower the threshold a little, raise `CAMERA_DET_SIZE`, or use the
  main stream.
