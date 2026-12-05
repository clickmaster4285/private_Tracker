"""4-Class Annotated Overlay Renderer, Session MP4 Recorder, Pre/Post Alert Clips & Per-Type Snapshots."""

from collections import deque
from datetime import datetime
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple
import math
import time
import cv2
import numpy as np

from .face_session import SessionTracker, StreakGate
from .geometry import SKELETON_LINKS, associate_person, fmt_hms, kp_px, xyxy_to_xywhn


def open_video_writer(out_path: Path, width: int, height: int, fps: float = 10.0) -> Tuple[cv2.VideoWriter, Path]:
    for codec, suffix in [("mp4v", ".mp4"), ("XVID", ".avi")]:
        cand = out_path.with_suffix(suffix)
        vw = cv2.VideoWriter(str(cand), cv2.VideoWriter_fourcc(*codec), float(fps), (int(width), int(height)))
        if vw.isOpened():
            return vw, cand
        vw.release()
    raise RuntimeError(f"Could not initialize OpenCV VideoWriter for {out_path}")


def draw_pose_and_mlp_overlay(
    frame: np.ndarray,
    persons: List[Dict[str, Any]],
    mobiles: List[Tuple[Any, float]],
    kin_debug: Dict[int, Tuple[float, Any]],
    img_w: int,
    img_h: int,
) -> None:
    for p in persons:
        kps = p["kps"]
        for a, b in SKELETON_LINKS:
            pa, pb = kp_px(kps, a, img_w, img_h), kp_px(kps, b, img_w, img_h)
            if pa is not None and pb is not None:
                cv2.line(frame, (int(pa[0]), int(pa[1])), (int(pb[0]), int(pb[1])), (230, 210, 60), 2, cv2.LINE_AA)
        for name, (kx, ky, _) in kps.items():
            pt = (int(kx * img_w), int(ky * img_h))
            cv2.circle(frame, pt, 6 if "wrist" in name else 4, (255, 80, 240) if "wrist" in name else (60, 240, 230), -1, cv2.LINE_AA)

    for idx, (box, _) in enumerate(mobiles):
        if idx not in kin_debug:
            continue
        person = associate_person(xyxy_to_xywhn(box, img_w, img_h), persons, img_w, img_h)
        if person is not None:
            pc = (int(0.5 * (box[0] + box[2])), int(0.5 * (box[1] + box[3])))
            wrists = [pt for nm in ("left_wrist", "right_wrist") if (pt := kp_px(person["kps"], nm, img_w, img_h)) is not None]
            if wrists:
                w_act = min(wrists, key=lambda pt: math.hypot(pt[0] - pc[0], pt[1] - pc[1]))
                cv2.line(frame, (int(w_act[0]), int(w_act[1])), pc, (255, 80, 240), 2, cv2.LINE_AA)

    if kin_debug:
        top_idx = max(kin_debug, key=lambda i: kin_debug[i][0])
        p_val, kv = kin_debug[top_idx]
        lines = [
            f"MLP 14-D Inputs (p={p_val:.2f}):",
            f"  face_d={kv[2]:.2f}  ar_px={kv[3]:.2f}  y_pos={kv[6]:.2f}",
            f"  wrist_d={kv[7]:.2f}  elev={kv[8]:+.2f}  aim={kv[12]:+.2f}",
            f"  elbow_L={kv[10]:.2f}  elbow_R={kv[11]:.2f}  pitch={kv[13]:+.2f}",
        ]
        px0, py0, pw_box, ph_box = 10, max(44, img_h - 102), 370, 92
        ov = frame.copy()
        cv2.rectangle(ov, (px0, py0), (px0 + pw_box, py0 + ph_box), (18, 22, 30), -1)
        cv2.addWeighted(ov, 0.72, frame, 0.28, 0, frame)
        for li, txt in enumerate(lines):
            cv2.putText(frame, txt, (px0 + 8, py0 + 20 + li * 21), cv2.FONT_HERSHEY_SIMPLEX, 0.48, (220, 245, 255), 1, cv2.LINE_AA)


def render_annotations(
    frame: np.ndarray,
    tracked_faces: List[Dict[str, Any]],
    det_out: Dict[str, Any],
    session: SessionTracker,
    active_pid: str,
    active_front_s: float,
    phone_gate: StreakGate,
    watch_gate: StreakGate,
    earbuds_gate: StreakGate,
    active_alerts: List[str],
    fps_ema: float,
    phone_thresh: float,
    watch_conf: float,
    show_pose_overlay: bool,
    record_session: bool,
    watch_enabled: bool,
    earbuds_enabled: bool,
    wrist_zoom_enabled: bool,
) -> None:
    h, w = frame.shape[:2]
    if show_pose_overlay:
        draw_pose_and_mlp_overlay(frame, det_out["persons"], det_out["mobiles"], det_out["kin_debug"], w, h)

    for tr in tracked_faces:
        x1, y1, x2, y2 = map(int, tr["box"])
        if tr["is_primary"]:
            col = (255, 190, 40)
            tag = f"{tr['pid']} | Front: {fmt_hms(tr['front_s'])} [PRIMARY]"
        else:
            col = (140, 150, 170)
            tag = "OTHER" + (f" (sim={tr['sim']:.2f})" if tr["sim"] is not None else "")
        cv2.rectangle(frame, (x1, y1), (x2, y2), col, 3 if tr["is_primary"] else 1)
        cv2.putText(frame, tag, (x1, max(56, y1 - 8)), cv2.FONT_HERSHEY_SIMPLEX, 0.56 if tr["is_primary"] else 0.46, col, 2 if tr["is_primary"] else 1)

    for (box, _), (status, tag, p_val) in zip(det_out["mobiles"], det_out["mobile_outcomes"]):
        x1, y1, x2, y2 = map(int, box)
        if status == "ACTIVE":
            col = (40, 40, 245) if phone_gate.active else (0, 180, 255)
            lbl = f"PHONE CAPTURE {p_val:.2f} ({min(phone_gate.pos, phone_gate.on_frames)}/{phone_gate.on_frames})"
        elif status == "PASSIVE":
            col, lbl = (70, 210, 95), f"PHONE PASSIVE {p_val:.2f}"
        else:
            col, lbl = (180, 210, 90), tag
        cv2.rectangle(frame, (x1, y1), (x2, y2), col, 3)
        cv2.putText(frame, lbl, (x1, max(56, y1 - 8)), cv2.FONT_HERSHEY_SIMPLEX, 0.56, col, 2)

    for box, cf in det_out["watches"]:
        x1, y1, x2, y2 = map(int, box)
        col = (255, 220, 0) if watch_gate.active else (180, 190, 80)
        lbl = f"WATCH {cf:.2f} ({min(watch_gate.pos, watch_gate.on_frames)}/{watch_gate.on_frames})" if watch_enabled else f"WATCH {cf:.2f} [MUTED]"
        cv2.rectangle(frame, (x1, y1), (x2, y2), col, 3 if watch_gate.active else 2)
        cv2.putText(frame, lbl, (x1, max(56, y1 - 8)), cv2.FONT_HERSHEY_SIMPLEX, 0.54, col, 2)

    for box, cf in det_out["earbuds"]:
        x1, y1, x2, y2 = map(int, box)
        col = (230, 50, 240) if earbuds_gate.active else (190, 120, 200)
        lbl = f"EARBUDS {cf:.2f} ({min(earbuds_gate.pos, earbuds_gate.on_frames)}/{earbuds_gate.on_frames})" if earbuds_enabled else f"EARBUDS {cf:.2f} [MUTED]"
        cv2.rectangle(frame, (x1, y1), (x2, y2), col, 3 if earbuds_gate.active else 2)
        cv2.putText(frame, lbl, (x1, max(56, y1 - 8)), cv2.FONT_HERSHEY_SIMPLEX, 0.54, col, 2)

    if phone_gate.active:
        banner_col = (25, 25, 195)
    elif watch_gate.active or earbuds_gate.active:
        banner_col = (150, 40, 140)
    elif session.state == "PRESENT":
        banner_col = (35, 95, 45)
    else:
        banner_col = (60, 65, 85)

    state_txt = f"ALERT: {'+'.join(active_alerts)}!" if active_alerts else session.state
    hud = (
        f"{state_txt} | {active_pid} Front:{fmt_hms(active_front_s)} | "
        f"Pres:{fmt_hms(session.present_total_s)} Abs:{fmt_hms(session.absent_total_s)} | "
        f"{fps_ema:.1f}fps {det_out['imgsz']} tau={phone_thresh:.2f} w={watch_conf:.2f} | "
        f"[W]{'ON' if watch_enabled else 'OFF'} [Z]{'ZM' if wrist_zoom_enabled else 'NO'} "
        f"[B]{'ON' if earbuds_enabled else 'OFF'} [V]{'REC' if record_session else 'OFF'} [Q]"
    )
    cv2.rectangle(frame, (0, 0), (w, 38), banner_col, -1)
    cv2.putText(frame, hud, (8, 25), cv2.FONT_HERSHEY_SIMPLEX, 0.43, (245, 248, 255), 1, cv2.LINE_AA)


class SessionRecorder:
    """Writes full session MP4, pre/post-buffered alert clips, & per-alert-type snapshots."""

    def __init__(
        self,
        session: SessionTracker,
        record_session: bool = True,
        save_alerts: bool = True,
        record_fps: float = 10.0,
        pre_roll_frames: int = 15,
        post_roll_frames: int = 15,
        snapshot_cooldown_s: float = 3.0,
    ):
        self.session = session
        self.record_session = bool(record_session)
        self.save_alerts = bool(save_alerts)
        self.record_fps = float(record_fps)
        self.post_roll_frames = int(post_roll_frames)
        self.snapshot_cooldown_s = float(snapshot_cooldown_s)
        self.frame_buffer: deque = deque(maxlen=max(1, int(pre_roll_frames)))
        self.session_writer: Optional[cv2.VideoWriter] = None
        self.session_video_path: Optional[Path] = None
        self.clip_writer: Optional[cv2.VideoWriter] = None
        self.active_clip_name: Optional[str] = None
        self.clip_post_rem = 0
        self.last_snap_ts: Dict[str, float] = {"PHONE_CAPTURE": 0.0, "WRISTWATCH": 0.0, "EARBUDS": 0.0}

    def step(
        self,
        annotated_frame: np.ndarray,
        active_alerts: List[str],
        alert_events: List[Tuple[str, float]],
        active_pid: str,
        active_front_s: float,
    ) -> Tuple[List[str], Optional[str]]:
        h, w = annotated_frame.shape[:2]
        if self.record_session:
            if self.session_writer is None:
                self.session_writer, self.session_video_path = open_video_writer(
                    self.session.session_dir / "session_recording", w, h, self.record_fps
                )
            self.session_writer.write(annotated_frame)
        elif self.session_writer is not None:
            self.session_writer.release()
            self.session_writer = None

        self.frame_buffer.append(annotated_frame.copy())
        if active_alerts:
            if self.clip_writer is None:
                tag_str = "-".join(active_alerts).lower()
                clip_stem = f"alert_clip_{tag_str}_{active_pid}_front{fmt_hms(active_front_s)}_{datetime.now().strftime('%H%M%S')}"
                self.clip_writer, clip_out = open_video_writer(self.session.clips_dir / clip_stem, w, h, self.record_fps)
                self.active_clip_name = clip_out.name
                for bf in self.frame_buffer:
                    self.clip_writer.write(bf)
            else:
                self.clip_writer.write(annotated_frame)
            self.clip_post_rem = self.post_roll_frames
        elif self.clip_writer is not None:
            if self.clip_post_rem > 0:
                self.clip_writer.write(annotated_frame)
                self.clip_post_rem -= 1
            else:
                self.clip_writer.release()
                self.clip_writer = None
                self.active_clip_name = None

        snaps_saved: List[str] = []
        if self.save_alerts and alert_events:
            now_wall = time.time()
            for atype, score in alert_events:
                if now_wall - self.last_snap_ts.get(atype, 0.0) >= self.snapshot_cooldown_s:
                    self.last_snap_ts[atype] = now_wall
                    snap_name = f"alert_{atype.lower()}_{active_pid}_front{fmt_hms(active_front_s)}_{datetime.now().strftime('%H%M%S')}_s{score:.2f}.jpg"
                    cv2.imwrite(str(self.session.alerts_dir / snap_name), annotated_frame)
                    self.session.log_alert(atype, active_pid, active_front_s, score, snap_name, self.active_clip_name)
                    snaps_saved.append(snap_name)

        return snaps_saved, self.active_clip_name

    def close(self) -> None:
        if self.session_writer is not None:
            self.session_writer.release()
            self.session_writer = None
        if self.clip_writer is not None:
            self.clip_writer.release()
            self.clip_writer = None
