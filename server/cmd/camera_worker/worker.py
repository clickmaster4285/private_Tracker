#!/usr/bin/env python3
"""camera_worker — camera attendance (server-side only, separate from face_worker).

Reads every CCTV camera registered in the CCTV module over RTSP, finds faces with SCRFD
(det_10g), embeds them with buffalo_l w600k_r50 (the exact preprocessing used at Enroll
Face — face_worker/embed.py) and matches them against every employee's enrolled templates.
A confirmed match is POSTed to the API, which stores the camera attendance event and opens
that employee's PC internet (DLP camera gate) for the current shift.

  python worker.py            # reads ../.env (server/.env), runs until Ctrl+C

API contract (X-Camera-Worker-Key = CAMERA_WORKER_API_KEY):
  GET  /api/v1/internal/camera-worker/config      cameras (+ RTSP login) + matching knobs
  GET  /api/v1/internal/camera-worker/templates   enrolled embeddings (ETag / 304)
  POST /api/v1/internal/camera-worker/detections  multipart detection JSON + snapshot JPEG
  POST /api/v1/internal/camera-worker/heartbeat   per-camera state for the web page
"""

from __future__ import annotations

import json
import os
import queue
import signal
import socket
import sys
import threading
import time
import traceback
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path

WORKER_DIR = Path(__file__).resolve().parent
# Lives under server/camera_worker or server/cmd/camera_worker — find server/.env either way.
SERVER_ROOT = WORKER_DIR.parent
if not (SERVER_ROOT / ".env").is_file():
    SERVER_ROOT = WORKER_DIR.parent.parent
SERVER_DOTENV = SERVER_ROOT / ".env"
FACE_WORKER_DIR = SERVER_ROOT / "face_worker"


def load_server_dotenv(path: Path = SERVER_DOTENV) -> None:
    if not path.is_file():
        return
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("export "):
            line = line[7:].strip()
        if "=" not in line:
            continue
        key, _, value = line.partition("=")
        key = key.strip()
        if not key or key in os.environ:
            continue
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
            value = value[1:-1]
        os.environ[key] = value


def env(name: str, default: str = "") -> str:
    return (os.environ.get(name) or default).strip()


def env_int(name: str, default: int) -> int:
    try:
        return int(env(name, str(default)))
    except ValueError:
        return default


def env_float(name: str, default: float) -> float:
    try:
        return float(env(name, str(default)))
    except ValueError:
        return default


load_server_dotenv()
# GPU for the face models (embed.py reads FACE_ORT_PROVIDERS). CPU is not a fallback:
# listing it makes ONNX Runtime keep running on the CPU when CUDA fails to load.
os.environ["FACE_ORT_PROVIDERS"] = env(
    "CAMERA_WORKER_ORT_PROVIDERS", "CUDAExecutionProvider,DmlExecutionProvider")
os.environ.setdefault("OPENCV_FFMPEG_CAPTURE_OPTIONS", "rtsp_transport;tcp|stimeout;10000000")
sys.path.insert(0, str(FACE_WORKER_DIR))

import cv2  # noqa: E402
import numpy as np  # noqa: E402
import onnxruntime  # noqa: E402
import requests  # noqa: E402

# det_10g declares 640-px output shapes in its metadata but runs fine at other sizes —
# ORT would print a shape warning on every frame. Errors still show.
onnxruntime.set_default_logger_severity(3)

from embed import (  # noqa: E402
    BuffaloEmbedder,
    DetectedFace,
    ScrfdDetector,
    align_face_112_from_kps,
    resolve_det_path,
    resolve_rec_path,
)

LOG_LOCK = threading.Lock()


def log(msg: str) -> None:
    with LOG_LOCK:
        print(f"[CameraWorker {datetime.now().strftime('%H:%M:%S')}] {msg}", flush=True)


def utcnow_iso() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def resolve_api_url() -> str:
    explicit = env("CAMERA_WORKER_API_URL") or env("FACE_WORKER_API_URL")
    if explicit:
        return explicit.rstrip("/")
    host = env("SERVER_HOST", "localhost") or "localhost"
    if host in ("0.0.0.0", "::", "[::]"):
        host = "localhost"
    return f"http://{host}:{env('SERVER_PORT', '8080') or '8080'}"


def mask_url(url: str) -> str:
    if "@" not in url or "://" not in url:
        return url
    scheme, rest = url.split("://", 1)
    creds, host = rest.split("@", 1)
    user = creds.split(":", 1)[0]
    return f"{scheme}://{user}:****@{host}"


# ───────────────────────────────────────────────────────────────── API client


class Api:
    def __init__(self, base: str, key: str) -> None:
        self.base = base
        self.http = requests.Session()
        self.http.headers["X-Camera-Worker-Key"] = key
        ca = env("CAMERA_WORKER_CA_FILE") or env("REQUESTS_CA_BUNDLE")
        if ca:
            self.http.verify = ca

    def url(self, path: str) -> str:
        return f"{self.base}/api/v1/internal/camera-worker{path}"

    def config(self) -> dict:
        r = self.http.get(self.url("/config"), timeout=20)
        r.raise_for_status()
        return r.json()

    def templates(self, etag: str) -> tuple[int, dict | None, str]:
        headers = {"If-None-Match": etag} if etag else {}
        r = self.http.get(self.url("/templates"), headers=headers, timeout=120)
        if r.status_code == 304:
            return 304, None, etag
        r.raise_for_status()
        return r.status_code, r.json(), r.headers.get("ETag", "")

    def detection(self, det: dict, jpeg: bytes | None) -> dict:
        files = {"snapshot": ("snapshot.jpg", jpeg, "image/jpeg")} if jpeg else None
        r = self.http.post(self.url("/detections"), data={"detection": json.dumps(det)}, files=files, timeout=30)
        if r.status_code == 400:
            log(f"detection rejected: {r.text[:200]}")
            return {"rejected": True}
        r.raise_for_status()
        return r.json()

    def heartbeat(self, payload: dict) -> None:
        r = self.http.post(self.url("/heartbeat"), json=payload, timeout=15)
        r.raise_for_status()


# ───────────────────────────────────────────────────────────────── templates


class TemplateBank:
    """All enrolled vectors in one L2-normalised matrix; match = one GPU-free dot product."""

    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.matrix = np.zeros((0, 512), dtype=np.float32)
        self.owner_idx = np.zeros((0,), dtype=np.int32)
        self.employees: list[tuple[str, str]] = []  # (employeeId, name)
        self.etag = ""

    def load(self, payload: dict, etag: str) -> None:
        vecs: list[np.ndarray] = []
        owners: list[int] = []
        employees: list[tuple[str, str]] = []
        for t in payload.get("templates") or []:
            vectors = t.get("vectors") or []
            if not vectors:
                continue
            idx = len(employees)
            employees.append((str(t.get("employeeId", "")), str(t.get("name", ""))))
            for v in vectors:
                a = np.asarray(v, dtype=np.float32).reshape(-1)
                n = float(np.linalg.norm(a))
                if a.shape[0] != 512 or n <= 0:
                    continue
                vecs.append(a / n)
                owners.append(idx)
        with self.lock:
            self.matrix = np.stack(vecs) if vecs else np.zeros((0, 512), dtype=np.float32)
            self.owner_idx = np.asarray(owners, dtype=np.int32)
            self.employees = employees
            self.etag = etag
        log(f"templates loaded: {len(employees)} employees, {len(vecs)} vectors")

    def count(self) -> int:
        with self.lock:
            return len(self.employees)

    def match(self, vec: np.ndarray) -> tuple[str, str, float, float] | None:
        """Best employee (id, name, score) + the best score of any OTHER employee."""
        with self.lock:
            if self.matrix.shape[0] == 0:
                return None
            sims = self.matrix @ vec
            per_emp = np.full(len(self.employees), -1.0, dtype=np.float32)
            np.maximum.at(per_emp, self.owner_idx, sims)
            order = np.argsort(-per_emp)
            best = int(order[0])
            second = float(per_emp[order[1]]) if len(order) > 1 else -1.0
            emp_id, name = self.employees[best]
            return emp_id, name, float(per_emp[best]), second


# ───────────────────────────────────────────────────────────────── cameras


@dataclass
class CameraState:
    id: int
    name: str
    url: str
    alt_url: str
    state: str = "connecting"
    last_error: str = ""
    frame: np.ndarray | None = None
    frame_at: float = 0.0
    analysed_at: float = 0.0
    frames: int = 0
    fps: float = 0.0
    faces: int = 0
    lock: threading.Lock = field(default_factory=threading.Lock)
    stop: threading.Event = field(default_factory=threading.Event)
    thread: threading.Thread | None = None


def _publish(cam: CameraState, frame: np.ndarray, window: list[float]) -> None:
    now = time.monotonic()
    with cam.lock:
        cam.frame = frame
        cam.frame_at = now
    cam.frames += 1
    window[1] += 1
    if now - window[0] >= 5.0:
        cam.fps = window[1] / (now - window[0])
        window[0], window[1] = now, 0


FFMPEG = ""  # resolved in main(); "" = use OpenCV
NO_WINDOW = 0x08000000 if os.name == "nt" else 0  # CREATE_NO_WINDOW


def resolve_ffmpeg() -> str:
    raw = env("CAMERA_WORKER_FFMPEG") or env("CCTV_FFMPEG_PATH")
    if raw.lower() == "off":
        return ""
    import shutil
    path = shutil.which(raw or "ffmpeg") or (raw if raw and Path(raw).is_file() else "")
    return path or ""


_CRED_RE = None
JPEG_SOI = bytes([0xFF, 0xD8])
JPEG_EOI = bytes([0xFF, 0xD9])


def scrub(text: str) -> str:
    """Remove user:password from any rtsp:// URL in a message (FFmpeg errors echo the URL)."""
    global _CRED_RE
    if _CRED_RE is None:
        import re
        _CRED_RE = re.compile(r"(rtsps?://[^:/@\s]+):[^@\s]*@", re.IGNORECASE)
    return _CRED_RE.sub(lambda m: m.group(1) + ":****@", text)


def read_ffmpeg(cam: CameraState, url: str, fps: float) -> str:
    """Pull frames with FFmpeg: GPU decode when possible, drop to `fps`, then hand over JPEGs
    (full resolution, ~1 MB each). Raw 4K frames are 25 MB each — 12 cameras of raw video
    is more than a pipe can carry, FFmpeg then stops reading the socket and the NVR resets
    the RTSP session. Returns the error text when the stream ends."""
    import subprocess
    max_w = env_int("CAMERA_WORKER_MAX_WIDTH", 3840)
    # "auto" used to leave HEVC on the CPU decoder. cuda is NVDEC; the JPEG encode
    # still runs on the CPU after hwdownload, at the analysis rate only.
    hw = env("CAMERA_WORKER_HWACCEL", "cuda")
    if hw.lower() == "auto":
        hw = "cuda"
    cmd = [FFMPEG, "-hide_banner", "-loglevel", "error", "-rtsp_transport", "tcp"]
    if hw.lower() in ("cuda", "nvdec"):
        cmd += ["-hwaccel", "cuda", "-hwaccel_device", "0", "-hwaccel_output_format", "cuda"]
        vf = (
            f"scale_cuda=w='min({max_w},iw)':h=-2:format=nv12,hwdownload,format=nv12,fps={fps:g}"
        )
    elif hw.lower() != "off":
        cmd += ["-hwaccel", hw]
        vf = f"fps={fps:g},scale='min({max_w},iw)':-2"
    else:
        vf = f"fps={fps:g},scale='min({max_w},iw)':-2"
    cmd += ["-i", url, "-an", "-vf", vf, "-c:v", "mjpeg", "-q:v", env("CAMERA_WORKER_JPEG_Q", "3"),
            "-f", "image2pipe", "pipe:1"]
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                            creationflags=NO_WINDOW, bufsize=0)
    err_tail: list[str] = []

    def drain_err() -> None:
        assert proc.stderr is not None
        for line in iter(proc.stderr.readline, b""):
            err_tail[:] = (err_tail + [scrub(line.decode("utf-8", "replace").strip())])[-3:]

    threading.Thread(target=drain_err, daemon=True).start()
    window = [time.monotonic(), 0]
    first = True
    pending = bytearray()
    try:
        assert proc.stdout is not None
        while not cam.stop.is_set():
            chunk = proc.stdout.read(1 << 20)
            if not chunk:
                break
            pending += chunk
            # Each JPEG ends with FF D9 (byte-stuffing keeps it out of the entropy data).
            while True:
                end = pending.find(JPEG_EOI)
                if end < 0:
                    break
                start = pending.find(JPEG_SOI)
                jpg = bytes(pending[start if 0 <= start < end else 0:end + 2])
                del pending[:end + 2]
                frame = cv2.imdecode(np.frombuffer(jpg, dtype=np.uint8), cv2.IMREAD_COLOR)
                if frame is None:
                    continue
                if first:
                    log(f"camera {cam.id} {cam.name!r} streaming {frame.shape[1]}x{frame.shape[0]} "
                        f"@ {fps:g} fps via ffmpeg ({mask_url(url)})")
                    cam.state, cam.last_error = "streaming", ""
                    first = False
                _publish(cam, frame, window)
            if len(pending) > 32 << 20:  # garbage without a JPEG end — resync
                pending.clear()
    finally:
        proc.kill()
        proc.wait(timeout=5)
    if cam.stop.is_set():
        return ""
    if first and not err_tail:
        return f"cannot open {mask_url(url)}"
    return "; ".join(err_tail) or "stream stopped sending frames"


def read_opencv(cam: CameraState, url: str) -> str:
    cap = cv2.VideoCapture(url, cv2.CAP_FFMPEG)
    if not cap.isOpened():
        cap.release()
        return f"cannot open {mask_url(url)}"
    log(f"camera {cam.id} {cam.name!r} streaming via OpenCV ({mask_url(url)})")
    cam.state, cam.last_error = "streaming", ""
    misses = 0
    window = [time.monotonic(), 0]
    try:
        while not cam.stop.is_set():
            ok, frame = cap.read()
            if not ok or frame is None:
                misses += 1
                if misses >= 25:
                    return "stream stopped sending frames"
                time.sleep(0.05)
                continue
            misses = 0
            _publish(cam, frame, window)
    finally:
        cap.release()
    return ""


def reader_loop(cam: CameraState, fps_fn) -> None:
    """Keep the newest frame of one camera; reconnect with back-off, try the other stream."""
    backoff = 2.0
    urls = [u for u in (cam.url, cam.alt_url) if u]
    use = 0
    while not cam.stop.is_set():
        url = urls[use % len(urls)]
        started = time.monotonic()
        err = read_ffmpeg(cam, url, fps_fn()) if FFMPEG else read_opencv(cam, url)
        cam.fps = 0.0
        if cam.stop.is_set():
            break
        err = scrub(err)
        cam.state, cam.last_error = "error", err
        if time.monotonic() - started > 60:
            backoff = 2.0  # it ran fine for a while — reconnect quickly
        else:
            use += 1  # failed fast: try the other stream next time
        log(f"camera {cam.id} {cam.name!r}: {err} — retry in {backoff:.0f}s")
        cam.stop.wait(backoff)
        backoff = min(backoff * 2, 60.0)


# ───────────────────────────────────────────────────────────────── worker


class Worker:
    def __init__(self) -> None:
        key = env("CAMERA_WORKER_API_KEY")
        if not key:
            raise SystemExit("CAMERA_WORKER_API_KEY is required (set it in server/.env)")
        self.api = Api(resolve_api_url(), key)
        self.worker_id = f"{socket.gethostname()}-{os.getpid()}"
        det, rec = resolve_det_path(), resolve_rec_path()
        if det is None or rec is None:
            raise SystemExit(
                "buffalo_l models missing: put det_10g.onnx + w600k_r50.onnx in server/models (FACE_MODELS_DIR) "
                "(run face_worker once to download them)")
        self.det_size = env_int("CAMERA_DET_SIZE", 1280)
        self.detector = ScrfdDetector(det, det_thresh=env_float("CAMERA_DET_SCORE", 0.6))
        self.embedder = BuffaloEmbedder(rec)
        active = self.detector.session.get_providers()
        self.device = next(
            (p for p in active if p in ("CUDAExecutionProvider", "DmlExecutionProvider")),
            ",".join(active),
        )
        log(f"models ready on {self.device} (det input {self.det_size}px)")
        if "CUDAExecutionProvider" not in self.device and "DmlExecutionProvider" not in self.device:
            raise SystemExit(
                f"face models are on {self.device}, not the GPU. "
                "Install onnxruntime-directml (Pascal / Quadro P4000) or onnxruntime-gpu "
                "(Turing or newer). The CPU package is refused."
            )

        self.bank = TemplateBank()
        self.cameras: dict[int, CameraState] = {}
        self.cam_lock = threading.Lock()
        self.cfg: dict = {}
        self.stop = threading.Event()
        self.reports: queue.Queue = queue.Queue(maxsize=1000)
        self.hits: dict[tuple[int, str], list[float]] = {}
        self.reported: dict[tuple[int, str], float] = {}
        self.infer_lock = threading.Lock()

    def reader_fps(self) -> float:
        """Frames per second FFmpeg hands over = analysis rate (CAMERA_FRAME_INTERVAL_MS)."""
        return max(0.5, min(10.0, 1000.0 / self.knob("frameIntervalMs", 500)))

    # knobs from the server (env fallback)
    def knob(self, name: str, default: float) -> float:
        v = self.cfg.get(name)
        return float(v) if isinstance(v, (int, float)) and v > 0 else default

    # ── config / templates

    def refresh(self) -> None:
        try:
            cfg = self.api.config()
        except Exception as e:  # noqa: BLE001
            log(f"config fetch failed: {e}")
            return
        self.cfg = cfg
        self.reconcile_cameras(cfg.get("cameras") or [])
        if cfg.get("templatesFingerprint") and f'"{cfg["templatesFingerprint"]}"' == self.bank.etag:
            return
        try:
            status, payload, etag = self.api.templates(self.bank.etag)
            if status != 304 and payload is not None:
                self.bank.load(payload, etag)
        except Exception as e:  # noqa: BLE001
            log(f"templates fetch failed: {e}")

    def reconcile_cameras(self, cams: list[dict]) -> None:
        prefer_sub = env("CAMERA_WORKER_STREAM", "main").lower() == "sub"
        wanted: dict[int, dict] = {int(c["id"]): c for c in cams if c.get("id")}
        with self.cam_lock:
            for cid in list(self.cameras):
                cur = self.cameras[cid]
                w = wanted.get(cid)
                if w is None or w.get("url") not in (cur.url, cur.alt_url):
                    cur.stop.set()
                    del self.cameras[cid]
                    log(f"camera {cid} {cur.name!r} removed")
            for cid, c in wanted.items():
                if cid in self.cameras:
                    self.cameras[cid].name = c.get("name") or self.cameras[cid].name
                    continue
                url, alt = c.get("url") or "", c.get("altUrl") or ""
                is_main = (c.get("stream") or "main") == "main"
                if prefer_sub and is_main and alt:
                    url, alt = alt, url
                cam = CameraState(id=cid, name=c.get("name") or str(cid), url=url, alt_url=alt)
                cam.thread = threading.Thread(target=reader_loop, args=(cam, self.reader_fps), daemon=True,
                                              name=f"cam-{cid}")
                self.cameras[cid] = cam
                cam.thread.start()
        log(f"{len(wanted)} camera(s) configured")

    # ── analysis

    def analyse(self, cam: CameraState) -> None:
        with cam.lock:
            frame = cam.frame
            frame_at = cam.frame_at
        if frame is None or frame_at <= cam.analysed_at:
            return
        cam.analysed_at = frame_at
        min_px = self.knob("minFacePx", 40)
        threshold = self.knob("matchThreshold", 0.45)
        margin = self.cfg.get("matchMargin", 0.05)
        margin = float(margin) if isinstance(margin, (int, float)) else 0.05
        with self.infer_lock:  # one GPU stream; sessions are thread-safe but this keeps latency even
            try:
                faces = self.detector.detect(frame, input_size=(self.det_size, self.det_size))
            except Exception as e:  # noqa: BLE001 — a fixed-shape det export only takes 640
                if self.det_size == 640:
                    raise
                log(f"detector rejected {self.det_size}px input ({e}) — using 640px")
                self.det_size = 640
                faces = self.detector.detect(frame, input_size=(640, 640))
            faces = [f for f in faces if max(f.w, f.h) >= min_px]
            cam.faces = len(faces)
            results = []
            for f in faces:
                crop = align_face_112_from_kps(frame, f.kps)
                if crop is None:
                    continue
                vec = np.asarray(self.embedder.embed_crop(crop), dtype=np.float32)
                m = self.bank.match(vec)
                if m:
                    results.append((f, m))
        now = time.monotonic()
        for f, (emp_id, name, score, second) in results:
            if score < threshold or score - second < margin:
                continue
            self.confirm(cam, frame, f, emp_id, name, score, now)

    def confirm(self, cam: CameraState, frame: np.ndarray, face: DetectedFace,
                emp_id: str, name: str, score: float, now: float) -> None:
        key = (cam.id, emp_id)
        hits = [t for t in self.hits.get(key, []) if now - t <= 10.0]
        hits.append(now)
        self.hits[key] = hits
        if len(hits) < int(self.knob("confirmHits", 2)):
            return
        dedup = self.knob("dedupSec", 60)
        if now - self.reported.get(key, -1e9) < dedup:
            return
        self.reported[key] = now
        self.hits[key] = []
        jpeg = snapshot(frame, face, f"{name} {score:.2f}")
        det = {
            "employeeId": emp_id,
            "cameraId": cam.id,
            "score": round(score, 4),
            "facePx": int(max(face.w, face.h)),
            "detectedAt": utcnow_iso(),
        }
        log(f"seen {name} ({emp_id}) on {cam.name!r} score={score:.3f} face={det['facePx']}px")
        try:
            self.reports.put_nowait((det, jpeg, 0))
        except queue.Full:
            log("report queue full — dropping detection")

    def analysis_loop(self) -> None:
        interval = 0.5
        while not self.stop.is_set():
            interval = self.knob("frameIntervalMs", 500) / 1000.0
            started = time.monotonic()
            with self.cam_lock:
                cams = list(self.cameras.values())
            for cam in cams:
                if self.stop.is_set():
                    break
                try:
                    self.analyse(cam)
                except Exception:  # noqa: BLE001
                    log(f"analyse camera {cam.id} failed:\n{traceback.format_exc()}")
            spent = time.monotonic() - started
            self.stop.wait(max(0.02, interval - spent))

    # ── reporting / heartbeat

    def report_loop(self) -> None:
        while not self.stop.is_set():
            try:
                det, jpeg, attempt = self.reports.get(timeout=1.0)
            except queue.Empty:
                continue
            try:
                res = self.api.detection(det, jpeg)
                if res.get("firstOfShift"):
                    log(f"→ {det['employeeId']} marked present for {res.get('workDate')} (PC internet opens)")
            except Exception as e:  # noqa: BLE001
                if attempt < 20:
                    log(f"report failed ({e}) — retry")
                    self.stop.wait(min(30.0, 2.0 * (attempt + 1)))
                    try:
                        self.reports.put_nowait((det, jpeg, attempt + 1))
                    except queue.Full:
                        pass
                else:
                    log(f"report dropped after retries: {det}")

    def heartbeat(self) -> None:
        with self.cam_lock:
            cams = list(self.cameras.values())
        now_wall = time.time()
        now_mono = time.monotonic()
        payload = {
            "workerId": self.worker_id,
            "device": self.device,
            "templates": self.bank.count(),
            "cameras": [
                {
                    "id": c.id,
                    "name": c.name,
                    "state": c.state if (c.state != "streaming" or now_mono - c.frame_at < 15) else "error",
                    "fps": round(c.fps, 1),
                    "faces": c.faces,
                    "lastFrameAt": (
                        datetime.fromtimestamp(now_wall - (now_mono - c.frame_at), timezone.utc)
                        .isoformat().replace("+00:00", "Z") if c.frame_at else None),
                    "lastError": c.last_error,
                }
                for c in cams
            ],
        }
        try:
            self.api.heartbeat(payload)
        except Exception as e:  # noqa: BLE001
            log(f"heartbeat failed: {e}")

    def run(self) -> int:
        log(f"API {self.api.base} worker={self.worker_id}")
        self.refresh()
        threading.Thread(target=self.analysis_loop, daemon=True, name="analysis").start()
        threading.Thread(target=self.report_loop, daemon=True, name="reports").start()
        last_refresh = last_beat = 0.0
        refresh_every = env_int("CAMERA_WORKER_REFRESH_SEC", 60)
        while not self.stop.is_set():
            now = time.monotonic()
            if now - last_beat >= 15:
                self.heartbeat()
                last_beat = now
            if now - last_refresh >= refresh_every:
                if last_refresh:
                    self.refresh()
                last_refresh = now
            self.stop.wait(1.0)
        with self.cam_lock:
            for c in self.cameras.values():
                c.stop.set()
        log("stopped")
        return 0


def snapshot(frame: np.ndarray, face: DetectedFace, label: str) -> bytes | None:
    """Face with its surroundings (≈4× the face box), boxed and labelled, ≤ 640 px wide."""
    h, w = frame.shape[:2]
    cx, cy = face.x + face.w / 2, face.y + face.h / 2
    half = max(face.w, face.h) * 2.0
    half = max(half, 120)
    x0, y0 = int(max(0, cx - half)), int(max(0, cy - half))
    x1, y1 = int(min(w, cx + half)), int(min(h, cy + half * 1.3))
    crop = frame[y0:y1, x0:x1].copy()
    if crop.size == 0:
        return None
    bx0, by0 = int(face.x - x0), int(face.y - y0)
    bx1, by1 = int(bx0 + face.w), int(by0 + face.h)
    cv2.rectangle(crop, (bx0, by0), (bx1, by1), (40, 200, 60), 2)
    cv2.putText(crop, label, (max(2, bx0), max(14, by0 - 6)), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (40, 200, 60), 1, cv2.LINE_AA)
    if crop.shape[1] > 640:
        s = 640.0 / crop.shape[1]
        crop = cv2.resize(crop, (640, int(crop.shape[0] * s)), interpolation=cv2.INTER_AREA)
    ok, buf = cv2.imencode(".jpg", crop, [cv2.IMWRITE_JPEG_QUALITY, 85])
    return buf.tobytes() if ok else None


def main() -> int:
    global FFMPEG
    FFMPEG = resolve_ffmpeg()
    log(f"frame reader: {'ffmpeg ' + FFMPEG if FFMPEG else 'OpenCV (ffmpeg not found — higher CPU)'}")
    worker = Worker()

    def on_signal(*_: object) -> None:
        worker.stop.set()

    signal.signal(signal.SIGINT, on_signal)
    if hasattr(signal, "SIGTERM"):
        signal.signal(signal.SIGTERM, on_signal)
    return worker.run()


if __name__ == "__main__":
    sys.exit(main())
