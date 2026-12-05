"""High-level ScreenGuardEngine (v3.1) orchestrating 4-class gadget detection, face lock, & recording."""

from datetime import datetime
from pathlib import Path
from typing import Any, Callable, Dict, List, Optional, Tuple, Union
import time
import cv2
import numpy as np

from .config import load_config
from .detector import MultiGadgetDetector
from .face_session import FaceIdentityDetector, PrimaryFaceTracker, SessionTracker, StreakGate
from .geometry import fmt_hms
from .recorder import SessionRecorder, render_annotations


class ScreenGuardEngine:
    """Single-object entrypoint for Python SDK calls, FastAPI microservice, or standalone webcam execution."""

    def __init__(
        self,
        config_path: Union[str, Path, None] = None,
        output_dir: Union[str, Path, None] = None,
        device_override: Optional[str] = None,
        on_event: Optional[Callable[[Dict[str, Any]], None]] = None,
    ):
        self.cfg = load_config(config_path)
        if device_override:
            self.cfg["device"] = str(device_override)
        if output_dir:
            self.cfg["recording"]["output_dir"] = str(Path(output_dir).resolve())

        mcfg = self.cfg["models"]
        fcfg = self.cfg["face_session"]
        acfg = self.cfg["alerts"]
        rcfg = self.cfg["recording"]

        # Load detector first so torch initializes before OpenCV DNN on Windows
        self.detector = MultiGadgetDetector(self.cfg)
        self.id_model = FaceIdentityDetector(
            mcfg["yunet_onnx"],
            mcfg["sface_onnx"],
            input_size=tuple(fcfg["yunet_input_size"]),
            score_thresh=float(fcfg["yunet_score_thresh"]),
        )
        self.face_tracker = PrimaryFaceTracker(
            self.id_model,
            primary_pid=str(fcfg.get("primary_pid", "P01")),
            primary_min_h_frac=float(fcfg["primary_min_h_frac"]),
            max_miss=int(fcfg["max_track_miss"]),
            reid_thresh=float(fcfg["reid_sim_thresh"]),
            embed_interval=int(fcfg["embed_every_n_frames"]),
        )

        sess_root = Path(self.cfg["recording"]["output_dir"])
        sess_root.mkdir(parents=True, exist_ok=True)
        self.session_dir = sess_root / f"session_{datetime.now().strftime('%Y%m%d_%H%M%S')}"
        self.session = SessionTracker(
            self.session_dir,
            stage1_model_name=self.detector.stage1_path.name,
            absent_grace_s=float(fcfg["absent_grace_s"]),
            on_event=on_event,
        )
        self.recorder = SessionRecorder(
            self.session,
            record_session=bool(rcfg["record_session"]),
            save_alerts=bool(acfg["save_snapshots"]),
            record_fps=float(rcfg["record_fps"]),
            pre_roll_frames=int(rcfg["pre_roll_frames"]),
            post_roll_frames=int(rcfg["post_roll_frames"]),
            snapshot_cooldown_s=float(acfg["snapshot_cooldown_s"]),
        )

        self.phone_gate = StreakGate(int(acfg.get("phone_streak_on", 3)), int(acfg.get("phone_streak_off", 3)))
        self.watch_gate = StreakGate(int(acfg.get("watch_streak_on", 2)), int(acfg.get("watch_streak_off", 5)))
        self.earbuds_gate = StreakGate(int(acfg.get("earbuds_streak_on", 3)), int(acfg.get("earbuds_streak_off", 3)))

        self.watch_alerts_enabled = bool(acfg.get("watch_enabled", True))
        self.earbuds_alerts_enabled = bool(acfg.get("earbuds_enabled", True))
        self.show_pose_overlay = bool(rcfg.get("show_pose_overlay", True))

        self.imgsz_options = [640, 960, 1280]
        self.imgsz_idx = self.imgsz_options.index(self.detector.stage1_imgsz) if self.detector.stage1_imgsz in self.imgsz_options else 0

        self.prev_mono = time.monotonic()
        self.fps_ema = 10.0
        self.last_status: Dict[str, Any] = {
            "pipeline": "ScreenGuard v3.1",
            "session_state": "ABSENT",
            "primary_id": "UNENROLLED",
            "alert_active": False,
            "active_alerts": [],
        }
        self._closed = False

    def reset_primary(self) -> None:
        self.face_tracker.reset()

    def update_alert_config(
        self,
        watch_enabled: Optional[bool] = None,
        earbuds_enabled: Optional[bool] = None,
        wrist_zoom: Optional[bool] = None,
        mouse_veto: Optional[bool] = None,
        phone_threshold: Optional[float] = None,
        watch_conf: Optional[float] = None,
        earbuds_conf: Optional[float] = None,
    ) -> Dict[str, Any]:
        """Dynamically toggle alert types or thresholds at runtime without restarting."""
        if watch_enabled is not None:
            self.watch_alerts_enabled = bool(watch_enabled)
            if not self.watch_alerts_enabled:
                self.watch_gate.reset()
        if earbuds_enabled is not None:
            self.earbuds_alerts_enabled = bool(earbuds_enabled)
            if not self.earbuds_alerts_enabled:
                self.earbuds_gate.reset()
        if wrist_zoom is not None:
            self.detector.watch_wrist_zoom = bool(wrist_zoom)
        if mouse_veto is not None:
            self.detector.mouse_veto_enabled = bool(mouse_veto)
        if phone_threshold is not None:
            self.detector.phone_alert_thresh = float(np.clip(phone_threshold, 0.05, 0.95))
        if watch_conf is not None:
            self.detector.class_conf[2] = float(np.clip(watch_conf, 0.10, 0.85))
        if earbuds_conf is not None:
            self.detector.class_conf[3] = float(np.clip(earbuds_conf, 0.10, 0.85))
        return {
            "watch_enabled": self.watch_alerts_enabled,
            "earbuds_enabled": self.earbuds_alerts_enabled,
            "wrist_zoom": self.detector.watch_wrist_zoom,
            "mouse_veto": self.detector.mouse_veto_enabled,
            "phone_threshold": round(self.detector.phone_alert_thresh, 2),
            "watch_conf": round(self.detector.class_conf[2], 2),
            "earbuds_conf": round(self.detector.class_conf[3], 2),
        }

    def process_frame(self, frame_bgr: np.ndarray, now_mono: Optional[float] = None) -> Tuple[np.ndarray, Dict[str, Any]]:
        """Process one BGR frame and return (annotated_bgr_frame, structured_json_telemetry)."""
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

        det_out = self.detector.detect_and_classify(
            raw_frame,
            yunet_faces,
            primary_track,
            imgsz_override=self.imgsz_options[self.imgsz_idx],
            need_pose_overlay=self.show_pose_overlay,
            watch_alerts_enabled=self.watch_alerts_enabled,
        )

        frame_max_phone_prob = float(det_out["frame_max_phone_prob"])
        max_watch_conf = float(det_out["max_watch_conf"])
        max_earbuds_conf = float(det_out["max_earbuds_conf"])

        phone_active = self.phone_gate.update(frame_max_phone_prob >= self.detector.phone_alert_thresh)
        watch_active = self.watch_gate.update(bool(det_out["watches"]) and self.watch_alerts_enabled)
        earbuds_active = self.earbuds_gate.update(bool(det_out["earbuds"]) and self.earbuds_alerts_enabled)

        active_alerts: List[str] = []
        alert_events: List[Tuple[str, float]] = []
        if phone_active:
            active_alerts.append("PHONE")
            if frame_max_phone_prob >= self.detector.phone_alert_thresh:
                alert_events.append(("PHONE_CAPTURE", frame_max_phone_prob))
        if watch_active:
            active_alerts.append("WATCH")
            if det_out["watches"]:
                alert_events.append(("WRISTWATCH", max_watch_conf))
        if earbuds_active:
            active_alerts.append("EARBUDS")
            if det_out["earbuds"]:
                alert_events.append(("EARBUDS", max_earbuds_conf))
        any_alert_active = len(active_alerts) > 0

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
            self.phone_gate,
            self.watch_gate,
            self.earbuds_gate,
            active_alerts,
            self.fps_ema,
            self.detector.phone_alert_thresh,
            self.detector.class_conf[2],
            self.show_pose_overlay,
            self.recorder.record_session,
            self.watch_alerts_enabled,
            self.earbuds_alerts_enabled,
            self.detector.watch_wrist_zoom,
        )

        snaps_saved, active_clip = self.recorder.step(
            annotated, active_alerts, alert_events, active_pid, active_front_s
        )

        # Structured detection list for host apps that draw custom UI overlays
        detections: List[Dict[str, Any]] = []
        for tr in tracked_faces:
            detections.append({
                "class_name": "face",
                "conf": round(float(tr["conf"]), 4),
                "bbox_xyxy": [round(float(v), 1) for v in tr["box"]],
                "person_id": tr["pid"],
                "is_primary": bool(tr["is_primary"]),
            })
        for (box, cf), (status, tag, p_val) in zip(det_out["mobiles"], det_out["mobile_outcomes"]):
            detections.append({
                "class_name": "phone",
                "conf": round(float(cf), 4),
                "bbox_xyxy": [round(float(v), 1) for v in box],
                "status": status,
                "label": tag,
                "capture_prob": round(float(p_val), 4),
            })
        for box, cf in det_out["watches"]:
            detections.append({
                "class_name": "wristwatch",
                "conf": round(float(cf), 4),
                "bbox_xyxy": [round(float(v), 1) for v in box],
            })
        for box, cf in det_out["earbuds"]:
            detections.append({
                "class_name": "earbuds",
                "conf": round(float(cf), 4),
                "bbox_xyxy": [round(float(v), 1) for v in box],
            })

        status = {
            "pipeline": "ScreenGuard v3.1",
            "stage1_model": self.detector.stage1_path.name,
            "timestamp": datetime.now().isoformat(timespec="seconds"),
            "session_state": self.session.state,
            "primary_id": active_pid,
            "primary_enrolled": self.face_tracker.enrolled,
            "front_time_s": round(active_front_s, 2),
            "front_time_hms": fmt_hms(active_front_s),
            "present_total_s": round(self.session.present_total_s, 2),
            "absent_total_s": round(self.session.absent_total_s, 2),
            "alert_active": any_alert_active,
            "active_alerts": active_alerts,
            "phone_alert_active": phone_active,
            "watch_alert_active": watch_active,
            "earbuds_alert_active": earbuds_active,
            "capture_prob": round(frame_max_phone_prob, 4),
            "watch_max_conf": round(max_watch_conf, 4),
            "earbuds_max_conf": round(max_earbuds_conf, 4),
            "alert_threshold": round(self.detector.phone_alert_thresh, 2),
            "num_faces": len(tracked_faces),
            "num_mobiles": len(det_out["mobiles"]),
            "num_watches": len(det_out["watches"]),
            "num_earbuds": len(det_out["earbuds"]),
            "detections": detections,
            "fps": round(self.fps_ema, 1),
            "snapshots_saved": snaps_saved,
            "snapshot_saved": snaps_saved[0] if snaps_saved else None,  # Backwards-compatible v1 field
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
        win_name = "ScreenGuard v3.1 (4-Class: Face + Phone + Watch + Earbuds) | [Q] Quit"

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
                    elif key in (ord("p"), ord("P")):
                        self.show_pose_overlay = not self.show_pose_overlay
                    elif key in (ord("w"), ord("W")):
                        self.update_alert_config(watch_enabled=not self.watch_alerts_enabled)
                    elif key in (ord("b"), ord("B")):
                        self.update_alert_config(earbuds_enabled=not self.earbuds_alerts_enabled)
                    elif key in (ord("z"), ord("Z")):
                        self.update_alert_config(wrist_zoom=not self.detector.watch_wrist_zoom)
                    elif key in (ord("s"), ord("S")):
                        self.recorder.save_alerts = not self.recorder.save_alerts
                    elif key in (ord("v"), ord("V")):
                        self.recorder.record_session = not self.recorder.record_session
                    elif key == ord("["):
                        self.update_alert_config(phone_threshold=self.detector.phone_alert_thresh - 0.05)
                    elif key == ord("]"):
                        self.update_alert_config(phone_threshold=self.detector.phone_alert_thresh + 0.05)
                    elif key == ord("-"):
                        self.update_alert_config(watch_conf=self.detector.class_conf[2] - 0.03)
                    elif key in (ord("="), ord("+")):
                        self.update_alert_config(watch_conf=self.detector.class_conf[2] + 0.03)
        except KeyboardInterrupt:
            pass
        finally:
            cap.release()
            if show_ui:
                cv2.destroyAllWindows()
            return self.close()
