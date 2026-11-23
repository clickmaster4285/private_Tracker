"""High-level ScreenGuardEngine orchestrating face tracking, Stage 1-3 capture detection, and recording."""

from datetime import datetime
from pathlib import Path
from typing import Any, Callable, Dict, Optional, Tuple, Union
import time
import cv2
import numpy as np

from .capture_detector import CapturePipeline
from .config import load_config
from .face_session import FaceIdentityDetector, PrimaryFaceTracker, SessionTracker
from .geometry import fmt_hms
from .recorder import SessionRecorder, render_annotations


class ScreenGuardEngine:
    """Single-object entrypoint for SDK calls, FastAPI streaming, or standalone webcam execution."""

    def __init__(
        self,
        config_path: Union[str, Path, None] = None,
        output_dir: Union[str, Path, None] = None,
        backend_override: Optional[str] = None,
        on_event: Optional[Callable[[Dict[str, Any]], None]] = None,
    ):
        self.cfg = load_config(config_path)
        if backend_override:
            self.cfg["backend"] = backend_override
        if output_dir:
            self.cfg["recording"]["output_dir"] = str(Path(output_dir).resolve())

        mcfg = self.cfg["models"]
        fcfg = self.cfg["face_session"]
        acfg = self.cfg["alerts"]
        rcfg = self.cfg["recording"]

        self.id_model = FaceIdentityDetector(
            mcfg["yunet_onnx"],
            mcfg["sface_onnx"],
            input_size=tuple(fcfg["yunet_input_size"]),
            score_thresh=float(fcfg["yunet_score_thresh"]),
        )
        self.face_tracker = PrimaryFaceTracker(
            self.id_model,
            primary_pid="P01",
            primary_min_h_frac=float(fcfg["primary_min_h_frac"]),
            max_miss=int(fcfg["max_track_miss"]),
            reid_thresh=float(fcfg["reid_sim_thresh"]),
            embed_interval=int(fcfg["embed_every_n_frames"]),
        )
        self.capture = CapturePipeline(self.cfg)

        sess_root = Path(self.cfg["recording"]["output_dir"])
        sess_root.mkdir(parents=True, exist_ok=True)
        self.session_dir = sess_root / f"session_{datetime.now().strftime('%Y%m%d_%H%M%S')}"
        self.session = SessionTracker(self.session_dir, absent_grace_s=float(fcfg["absent_grace_s"]), on_event=on_event)
        self.recorder = SessionRecorder(
            self.session,
            record_session=bool(rcfg["record_session"]),
            save_alerts=bool(acfg["save_snapshots"]),
            record_fps=float(rcfg["record_fps"]),
            pre_roll_frames=int(rcfg["pre_roll_frames"]),
            post_roll_frames=int(rcfg["post_roll_frames"]),
            snapshot_cooldown_s=float(acfg["snapshot_cooldown_s"]),
        )

        self.streak_on = int(acfg["streak_on"])
        self.streak_off = int(acfg["streak_off"])
        self.show_pose_overlay = bool(rcfg["show_pose_overlay"])
        self.imgsz_options = [640, 960, 1280]
        self.imgsz_idx = self.imgsz_options.index(self.capture.stage1_imgsz) if self.capture.stage1_imgsz in self.imgsz_options else 0

        self.prev_mono = time.monotonic()
        self.fps_ema = 12.0
        self.pos_streak = 0
        self.safe_streak = 0
        self.alert_active = False
        self.last_status: Dict[str, Any] = {"state": "ABSENT", "primary_id": "UNENROLLED", "alert_active": False}
        self._closed = False

    def reset_primary(self) -> None:
        self.face_tracker.reset()

    def process_frame(self, frame_bgr: np.ndarray, now_mono: Optional[float] = None) -> Tuple[np.ndarray, Dict[str, Any]]:
        """Process one BGR frame and return (annotated_frame, structured_telemetry)."""
        t0 = time.perf_counter()
        mono = time.monotonic() if now_mono is None else float(now_mono)
        dt_s = min(1.0, max(1e-3, mono - self.prev_mono))
        self.prev_mono = mono

        raw_frame = frame_bgr.copy()
        annotated = frame_bgr.copy()
        h, w = raw_frame.shape[:2]

        yunet_faces = self.id_model.detect(raw_frame)
        tracked_faces = self.face_tracker.update(raw_frame, yunet_faces, w, h, dt_s)
        primary_track = next((r for r in tracked_faces if r["is_primary"]), None)
        self.session.update(primary_track, dt_s, mono)

        det_out = self.capture.detect_and_classify(raw_frame, yunet_faces, imgsz_override=self.imgsz_options[self.imgsz_idx])
        frame_max_prob = float(det_out["frame_max_prob"])

        if frame_max_prob >= self.capture.alert_thresh:
            self.pos_streak += 1
            self.safe_streak = 0
            if self.pos_streak >= self.streak_on:
                self.alert_active = True
        else:
            self.safe_streak += 1
            self.pos_streak = 0
            if self.safe_streak >= self.streak_off:
                self.alert_active = False

        infer_ms = (time.perf_counter() - t0) * 1000.0
        self.fps_ema = 0.85 * self.fps_ema + 0.15 * min(120.0, 1000.0 / max(1.0, infer_ms))

        active_pid = self.face_tracker.primary_pid if self.face_tracker.enrolled else "UNENROLLED"
        active_front_s = float(self.face_tracker.front_s)

        render_annotations(
            annotated,
            tracked_faces,
            det_out,
            self.session,
            active_pid,
            active_front_s,
            self.alert_active,
            self.pos_streak,
            self.streak_on,
            self.fps_ema,
            self.capture.alert_thresh,
            self.capture.backend,
            self.show_pose_overlay,
            self.recorder.record_session,
            self.capture.use_fallback,
        )

        snap_saved, active_clip = self.recorder.step(
            annotated, self.alert_active, frame_max_prob, self.capture.alert_thresh, active_pid, active_front_s
        )

        status = {
            "timestamp": datetime.now().isoformat(timespec="seconds"),
            "backend": self.capture.backend,
            "session_state": self.session.state,
            "primary_id": active_pid,
            "primary_enrolled": self.face_tracker.enrolled,
            "front_time_s": round(active_front_s, 2),
            "front_time_hms": fmt_hms(active_front_s),
            "present_total_s": round(self.session.present_total_s, 2),
            "absent_total_s": round(self.session.absent_total_s, 2),
            "alert_active": self.alert_active,
            "capture_prob": round(frame_max_prob, 4),
            "alert_threshold": round(self.capture.alert_thresh, 2),
            "num_faces": len(tracked_faces),
            "num_mobiles": len(det_out["mobiles"]),
            "fps": round(self.fps_ema, 1),
            "snapshot_saved": snap_saved,
            "active_clip": active_clip,
            "session_dir": str(self.session_dir),
        }
        self.last_status = status
        return annotated, status

    def close(self) -> Dict[str, Any]:
        if self._closed:
            return {}
        self._closed = True
        self.recorder.close()
        per_person = {self.face_tracker.primary_pid: self.face_tracker.front_s} if self.face_tracker.enrolled else {}
        return self.session.finalize(per_person, self.recorder.session_video_path)

    def run_webcam(self, camera_index: Optional[int] = None, show_ui: bool = True) -> Dict[str, Any]:
        cam_cfg = self.cfg["camera"]
        cam_idx = int(cam_cfg["index"] if camera_index is None else camera_index)
        cap = cv2.VideoCapture(cam_idx, cv2.CAP_DSHOW)
        if not cap.isOpened():
            cap.release()
            cap = cv2.VideoCapture(cam_idx)
        if not cap.isOpened():
            raise RuntimeError(f"Could not open webcam index {cam_idx}")

        cap.set(cv2.CAP_PROP_FRAME_WIDTH, int(cam_cfg["width"]))
        cap.set(cv2.CAP_PROP_FRAME_HEIGHT, int(cam_cfg["height"]))
        cap.set(cv2.CAP_PROP_FPS, int(cam_cfg["fps"]))
        win_name = "ScreenGuard Live Monitor ([Q] Quit)"

        try:
            while True:
                ok, frame = cap.read()
                if not ok or frame is None:
                    continue
                annotated, _ = self.process_frame(frame)
                if show_ui:
                    cv2.imshow(win_name, annotated)
                    key = cv2.waitKey(1) & 0xFF
                    if key in (ord("q"), ord("Q"), 27):
                        break
                    elif key in (ord("e"), ord("E")):
                        self.reset_primary()
                    elif key in (ord("r"), ord("R")):
                        self.imgsz_idx = (self.imgsz_idx + 1) % len(self.imgsz_options)
                    elif key in (ord("m"), ord("M")):
                        self.capture.use_fallback = not self.capture.use_fallback
                    elif key in (ord("p"), ord("P")):
                        self.show_pose_overlay = not self.show_pose_overlay
                    elif key in (ord("s"), ord("S")):
                        self.recorder.save_alerts = not self.recorder.save_alerts
                    elif key in (ord("v"), ord("V")):
                        self.recorder.record_session = not self.recorder.record_session
                    elif key == ord("["):
                        self.capture.alert_thresh = max(0.05, round(self.capture.alert_thresh - 0.05, 2))
                    elif key == ord("]"):
                        self.capture.alert_thresh = min(0.95, round(self.capture.alert_thresh + 0.05, 2))
        except KeyboardInterrupt:
            pass
        finally:
            cap.release()
            if show_ui:
                cv2.destroyAllWindows()
            return self.close()
