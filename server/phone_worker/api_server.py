"""Local loopback (127.0.0.1) FastAPI + WebSocket microservice for host-app integration (ScreenGuard v3.1)."""

import os
os.environ.setdefault("KMP_DUPLICATE_LIB_OK", "TRUE")

import asyncio
from contextlib import asynccontextmanager
import threading
import time
from typing import Any, Dict, List, Optional
from pydantic import BaseModel
import cv2
import numpy as np
from fastapi import FastAPI, File, UploadFile, WebSocket, WebSocketDisconnect
from fastapi.responses import JSONResponse, StreamingResponse

from screenguard import ScreenGuardEngine, __version__, load_config


class AlertConfigPatch(BaseModel):
    watch_enabled: Optional[bool] = None
    earbuds_enabled: Optional[bool] = None
    wrist_zoom: Optional[bool] = None
    mouse_veto: Optional[bool] = None
    phone_threshold: Optional[float] = None
    watch_conf: Optional[float] = None
    earbuds_conf: Optional[float] = None


class ServiceState:
    def __init__(self, config_path: str = "config.yaml", own_camera: bool = False):
        self.cfg = load_config(config_path)
        self.own_camera = own_camera
        self.lock = threading.Lock()
        self.event_queue: List[Dict[str, Any]] = []
        self.latest_jpeg: bytes = b""
        self.stop_flag = False
        self.engine = ScreenGuardEngine(config_path=config_path, on_event=self._on_event)
        self.cam_thread: Optional[threading.Thread] = None

    def _on_event(self, ev: Dict[str, Any]) -> None:
        with self.lock:
            self.event_queue.append(ev)
            if len(self.event_queue) > 300:
                self.event_queue = self.event_queue[-300:]

    def start_camera_worker(self) -> None:
        if not self.own_camera or self.cam_thread is not None:
            return
        cam_cfg = self.cfg["camera"]
        cap = cv2.VideoCapture(int(cam_cfg["index"]), cv2.CAP_DSHOW)
        if not cap.isOpened():
            cap.release()
            cap = cv2.VideoCapture(int(cam_cfg["index"]))
        cap.set(cv2.CAP_PROP_FRAME_WIDTH, int(cam_cfg["width"]))
        cap.set(cv2.CAP_PROP_FRAME_HEIGHT, int(cam_cfg["height"]))

        def _loop() -> None:
            while not self.stop_flag and cap.isOpened():
                ok, frame = cap.read()
                if not ok or frame is None:
                    time.sleep(0.01)
                    continue
                with self.lock:
                    ann, _ = self.engine.process_frame(frame)
                    ok_jpg, buf = cv2.imencode(".jpg", ann)
                    if ok_jpg:
                        self.latest_jpeg = buf.tobytes()
            cap.release()

        self.cam_thread = threading.Thread(target=_loop, daemon=True)
        self.cam_thread.start()

    def shutdown(self) -> None:
        self.stop_flag = True
        if self.cam_thread is not None:
            self.cam_thread.join(timeout=2.0)
        with self.lock:
            self.engine.close()


OWN_CAMERA = os.environ.get("SCREENGUARD_OWN_CAMERA", "0") == "1"
CONFIG_PATH = os.environ.get("SCREENGUARD_CONFIG", "config.yaml")
state: Optional[ServiceState] = None


@asynccontextmanager
async def lifespan(app: FastAPI):
    global state
    state = ServiceState(CONFIG_PATH, own_camera=OWN_CAMERA)
    state.start_camera_worker()
    try:
        yield
    finally:
        state.shutdown()


app = FastAPI(title="ScreenGuard AI v3.1 Integration API", version=__version__, lifespan=lifespan)


@app.get("/health")
def health() -> JSONResponse:
    return JSONResponse({
        "ok": state is not None,
        "version": __version__,
        "backend": state.engine.detector.backend if state else "onnx",
        "stage1_model": state.engine.detector.stage1_path.name if state else None,
        "device": state.engine.detector.device_label if state else None,
        "classes": {0: "face", 1: "phone", 2: "wristwatch", 3: "earbuds"},
    })


@app.get("/status")
def get_status() -> JSONResponse:
    assert state is not None
    with state.lock:
        return JSONResponse(state.engine.last_status)


@app.post("/session/reset")
def reset_primary() -> JSONResponse:
    assert state is not None
    with state.lock:
        state.engine.reset_primary()
    return JSONResponse({"ok": True, "message": "Primary face enrollment cleared; next foreground face locks as P01."})


@app.post("/config/alerts")
def update_alerts(patch: AlertConfigPatch) -> JSONResponse:
    """Dynamically toggle watch/earbuds alerts, wrist-zoom, mouse-veto, or thresholds at runtime."""
    assert state is not None
    with state.lock:
        updated = state.engine.update_alert_config(**patch.model_dump())
    return JSONResponse({"ok": True, "config": updated})


@app.post("/analyze_frame")
async def analyze_frame(file: UploadFile = File(...)) -> JSONResponse:
    """Receive a single JPEG/PNG frame from the host application when the host app owns the webcam."""
    assert state is not None
    data = await file.read()
    arr = np.frombuffer(data, dtype=np.uint8)
    frame = cv2.imdecode(arr, cv2.IMREAD_COLOR)
    if frame is None:
        return JSONResponse({"error": "Invalid image bytes"}, status_code=400)
    with state.lock:
        ann, status = state.engine.process_frame(frame)
        ok_jpg, buf = cv2.imencode(".jpg", ann)
        if ok_jpg:
            state.latest_jpeg = buf.tobytes()
    return JSONResponse(status)


@app.get("/stream")
async def mjpeg_stream():
    """Live annotated MJPEG stream for embedding directly into a browser/Electron/desktop UI."""
    async def _gen():
        while state is not None and not state.stop_flag:
            with state.lock:
                jpg = state.latest_jpeg
            if jpg:
                yield b"--frame\r\nContent-Type: image/jpeg\r\n\r\n" + jpg + b"\r\n"
            await asyncio.sleep(0.08)

    return StreamingResponse(_gen(), media_type="multipart/x-mixed-replace; boundary=frame")


@app.websocket("/ws/events")
async def ws_events(websocket: WebSocket) -> None:
    """Push real-time JSON events: PERSON_ENTER/ABSENT/RETURN, PHONE_CAPTURE_ALERT, WRISTWATCH_ALERT, EARBUDS_ALERT."""
    await websocket.accept()
    sent_count = 0
    try:
        while state is not None and not state.stop_flag:
            with state.lock:
                pending = state.event_queue[sent_count:]
                sent_count = len(state.event_queue)
            for ev in pending:
                await websocket.send_json(ev)
            await asyncio.sleep(0.15)
    except WebSocketDisconnect:
        pass


if __name__ == "__main__":
    import uvicorn

    cfg = load_config(CONFIG_PATH)
    uvicorn.run(app, host=cfg["server"]["host"], port=int(cfg["server"]["port"]))
