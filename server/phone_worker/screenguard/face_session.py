"""Hardened Primary Face ID (YuNet + SFace, P01), Hysteresis StreakGate, & Multi-Type SessionTracker."""

from collections import Counter
import csv
import json
from datetime import datetime
from pathlib import Path
from typing import Any, Callable, Dict, List, Optional, Tuple
import cv2
import numpy as np

from .geometry import box_iou_xyxy, fmt_hms


class StreakGate:
    """Hysteresis streak counter (on_frames consecutive hits to trigger, off_frames misses to clear)."""

    def __init__(self, on_frames: int = 3, off_frames: int = 3):
        self.on_frames = max(1, int(on_frames))
        self.off_frames = max(1, int(off_frames))
        self.pos = 0
        self.neg = 0
        self.active = False

    def reset(self) -> None:
        self.pos = 0
        self.neg = 0
        self.active = False

    def update(self, hit: bool) -> bool:
        if hit:
            self.pos += 1
            self.neg = 0
            if self.pos >= self.on_frames:
                self.active = True
        else:
            self.neg += 1
            self.pos = 0
            if self.neg >= self.off_frames:
                self.active = False
        return self.active


class FaceIdentityDetector:
    """OpenCV YuNet face + 5-landmark detector paired with SFace 128-D recognizer (constant input size)."""

    def __init__(self, yunet_path: str, sface_path: str, input_size: Tuple[int, int] = (640, 360), score_thresh: float = 0.60):
        self.input_size = (int(input_size[0]), int(input_size[1]))
        self.detector = cv2.FaceDetectorYN_create(str(yunet_path), "", self.input_size, float(score_thresh), 0.30, 5000)
        self.recognizer = cv2.FaceRecognizerSF_create(str(sface_path), "")
        dummy = np.zeros((self.input_size[1], self.input_size[0], 3), dtype=np.uint8)
        self.detector.detect(dummy)

    def detect(self, raw_frame_bgr: np.ndarray) -> List[Dict[str, Any]]:
        h_img, w_img = raw_frame_bgr.shape[:2]
        in_w, in_h = self.input_size
        small = cv2.resize(raw_frame_bgr, (in_w, in_h))
        _, dets = self.detector.detect(small)
        out: List[Dict[str, Any]] = []
        if dets is None:
            return out
        sx, sy = w_img / float(in_w), h_img / float(in_h)
        for row in dets:
            f = row.copy()
            f[0::2][:7] *= sx
            f[1::2][:7] *= sy
            x1, y1 = max(0.0, float(f[0])), max(0.0, float(f[1]))
            x2, y2 = min(float(w_img), x1 + float(f[2])), min(float(h_img), y1 + float(f[3]))
            if x2 > x1 + 12 and y2 > y1 + 12:
                out.append({"box": np.array([x1, y1, x2, y2], dtype=np.float32), "conf": float(f[-1]), "row": f})
        return out

    def embed(self, raw_frame_bgr: np.ndarray, yunet_row: Optional[np.ndarray]) -> Optional[np.ndarray]:
        if yunet_row is None:
            return None
        aligned = self.recognizer.alignCrop(raw_frame_bgr, yunet_row)
        return self.recognizer.feature(aligned)

    def cosine_sim(self, feat_a: Optional[np.ndarray], feat_b: Optional[np.ndarray]) -> float:
        if feat_a is None or feat_b is None:
            return 0.0
        return float(self.recognizer.match(feat_a, feat_b, cv2.FaceRecognizerSF_FR_COSINE))


class PrimaryFaceTracker:
    """Locks one primary operator ID (P01) via SFace identity with multi-person swap resistance."""

    def __init__(
        self,
        face_id_model: FaceIdentityDetector,
        primary_pid: str = "P01",
        primary_min_h_frac: float = 0.14,
        max_miss: int = 3,
        reid_thresh: float = 0.38,
        embed_interval: int = 3,
        max_prototypes: int = 6,
    ):
        self.id_model = face_id_model
        self.primary_pid = primary_pid
        self.primary_min_h_frac = float(primary_min_h_frac)
        self.max_miss = int(max_miss)
        self.reid_thresh = float(reid_thresh)
        self.embed_interval = int(embed_interval)
        self.max_prototypes = int(max_prototypes)
        self.reset()

    def reset(self) -> None:
        self.enrolled = False
        self.prototypes: List[np.ndarray] = []
        self.active_box: Optional[np.ndarray] = None
        self.miss = 0
        self.age = 0
        self.front_s = 0.0
        self.pending_reid_hits = 0

    def _max_sim(self, emb: Optional[np.ndarray]) -> float:
        if emb is None or not self.prototypes:
            return 0.0
        return max(self.id_model.cosine_sim(emb, p) for p in self.prototypes)

    def _update_prototypes(self, emb: Optional[np.ndarray], sim: float) -> None:
        if emb is None or sim < 0.42:
            return
        if len(self.prototypes) < self.max_prototypes and sim < 0.78:
            self.prototypes.append(emb.copy())
        elif self.prototypes:
            best_i = int(np.argmax([self.id_model.cosine_sim(emb, p) for p in self.prototypes]))
            upd = 0.80 * self.prototypes[best_i] + 0.20 * emb
            norm = float(np.linalg.norm(upd))
            if norm > 1e-6:
                self.prototypes[best_i] = (upd / norm).astype(np.float32)

    def update(self, raw_frame_bgr: np.ndarray, yunet_faces: List[Dict[str, Any]], img_w: int, img_h: int, dt_s: float) -> List[Dict[str, Any]]:
        items: List[Dict[str, Any]] = []
        for det in yunet_faces:
            box = det["box"]
            h_frac = (box[3] - box[1]) / max(1.0, float(img_h))
            area = max(1.0, float(box[2] - box[0]) * float(box[3] - box[1]))
            items.append({
                "box": box, "conf": det["conf"], "row": det["row"],
                "h_frac": h_frac, "area": area, "pid": "OTHER",
                "front_s": 0.0, "is_primary": False, "sim": None,
            })

        if not items:
            self.pending_reid_hits = 0
            if self.active_box is not None:
                self.miss += 1
                if self.miss > self.max_miss:
                    self.active_box = None
            return items

        if not self.enrolled:
            fg = [it for it in items if it["h_frac"] >= self.primary_min_h_frac and it["conf"] >= 0.70]
            if fg:
                chosen = max(fg, key=lambda it: it["area"])
                emb = self.id_model.embed(raw_frame_bgr, chosen["row"])
                if emb is not None:
                    self.enrolled = True
                    self.prototypes = [emb]
                    self.active_box = chosen["box"]
                    self.miss, self.age = 0, 1
                    self.pending_reid_hits = 0
                    self.front_s += dt_s
                    chosen.update({"pid": self.primary_pid, "front_s": self.front_s, "is_primary": True, "sim": 1.0})
            return items

        matched = None
        if self.active_box is not None:
            active_h = max(1.0, float(self.active_box[3] - self.active_box[1]))
            best_iou = 0.25
            for it in items:
                cand_h = max(1.0, float(it["box"][3] - it["box"][1]))
                if it["h_frac"] < self.primary_min_h_frac * 0.75:
                    continue
                if min(active_h, cand_h) / max(active_h, cand_h) < 0.60:
                    continue
                iou = box_iou_xyxy(self.active_box, it["box"])
                if iou >= best_iou:
                    best_iou = iou
                    matched = it
            if matched is not None and (len(items) > 1 or best_iou < 0.45 or (self.age + 1) % self.embed_interval == 0):
                emb = self.id_model.embed(raw_frame_bgr, matched["row"])
                sim = self._max_sim(emb)
                matched["sim"] = sim
                if emb is not None and sim < (self.reid_thresh - 0.02):
                    matched = None
                    self.active_box = None
                elif emb is not None and sim >= 0.48 and (len(items) == 1 or best_iou >= 0.50):
                    self._update_prototypes(emb, sim)

        if matched is None:
            if self.active_box is not None:
                self.miss += 1
                if self.miss > self.max_miss:
                    self.active_box = None
            if self.active_box is None:
                best_cand, best_sim = None, self.reid_thresh
                for it in items:
                    if it["h_frac"] < self.primary_min_h_frac * 0.80 or it["conf"] < 0.70:
                        continue
                    emb = self.id_model.embed(raw_frame_bgr, it["row"])
                    sim = self._max_sim(emb)
                    it["sim"] = sim
                    if sim >= best_sim:
                        best_sim, best_cand = sim, it
                if best_cand is not None:
                    if best_sim >= 0.48:
                        matched = best_cand
                        matched["sim"] = best_sim
                    else:
                        self.pending_reid_hits += 1
                        if self.pending_reid_hits >= 2:
                            matched = best_cand
                            matched["sim"] = best_sim
                else:
                    self.pending_reid_hits = 0

        if matched is not None:
            self.pending_reid_hits = 0
            self.active_box = matched["box"]
            self.miss = 0
            self.age += 1
            self.front_s += dt_s
            matched.update({"pid": self.primary_pid, "front_s": self.front_s, "is_primary": True})
        return items


class SessionTracker:
    """Manages PRESENT vs ABSENT intervals, JSONL event stream, multi-type alerts_log.csv, & summary export."""

    def __init__(
        self,
        session_dir: Path,
        stage1_model_name: str = "detector_model.onnx",
        absent_grace_s: float = 1.5,
        on_event: Optional[Callable[[Dict[str, Any]], None]] = None,
    ):
        self.session_dir = Path(session_dir)
        self.stage1_model_name = stage1_model_name
        self.alerts_dir = self.session_dir / "alerts"
        self.clips_dir = self.session_dir / "clips"
        self.alerts_dir.mkdir(parents=True, exist_ok=True)
        self.clips_dir.mkdir(parents=True, exist_ok=True)
        self.events_path = self.session_dir / "events.jsonl"
        self.on_event = on_event
        self.absent_grace_s = float(absent_grace_s)
        self.started_iso = datetime.now().isoformat(timespec="seconds")
        self.state = "ABSENT"
        self.active_pid: Optional[str] = None
        self.last_seen_mono: Optional[float] = None
        self.present_total_s = 0.0
        self.absent_total_s = 0.0
        self.streak_s = 0.0
        self.seg_start_iso = self.started_iso
        self.seg_dur_s = 0.0
        self.segments: List[Dict[str, Any]] = []
        self.alerts: List[Dict[str, Any]] = []
        self._emit_event("SESSION_START", {"pipeline": "ScreenGuard v3.1", "session_dir": str(self.session_dir)})

    def _emit_event(self, event_type: str, payload: Dict[str, Any]) -> None:
        ev = {"timestamp": datetime.now().isoformat(timespec="seconds"), "event": event_type, **payload}
        with self.events_path.open("a", encoding="utf-8") as fh:
            fh.write(json.dumps(ev) + "\n")
        if self.on_event is not None:
            self.on_event(ev)

    def _close_segment(self, now_iso: str) -> None:
        if self.seg_dur_s > 0.0:
            self.segments.append({
                "state": self.state,
                "person_id": self.active_pid or "NONE",
                "start_time": self.seg_start_iso,
                "end_time": now_iso,
                "duration_s": round(self.seg_dur_s, 2),
                "duration_hms": fmt_hms(self.seg_dur_s),
            })
        self.seg_start_iso = now_iso
        self.seg_dur_s = 0.0

    def update(self, primary_track: Optional[Dict[str, Any]], dt_s: float, now_mono: float) -> None:
        now_iso = datetime.now().isoformat(timespec="seconds")
        if primary_track is not None:
            pid = primary_track["pid"]
            self.last_seen_mono = now_mono
            if self.state != "PRESENT" or self.active_pid != pid:
                was_absent = (self.state == "ABSENT" and len(self.segments) > 0)
                self._close_segment(now_iso)
                self.state = "PRESENT"
                self.active_pid = pid
                self.streak_s = 0.0
                self._emit_event("PERSON_RETURN" if was_absent else "PERSON_ENTER", {"person_id": pid, "front_s": round(primary_track["front_s"], 2)})
            self.present_total_s += dt_s
            self.streak_s += dt_s
            self.seg_dur_s += dt_s
        else:
            miss_s = (now_mono - self.last_seen_mono) if self.last_seen_mono is not None else 1e9
            if self.state == "PRESENT" and miss_s < self.absent_grace_s:
                self.present_total_s += dt_s
                self.streak_s += dt_s
                self.seg_dur_s += dt_s
            else:
                if self.state != "ABSENT":
                    prev_pid = self.active_pid
                    self._close_segment(now_iso)
                    self.state = "ABSENT"
                    self.active_pid = None
                    self.streak_s = 0.0
                    self._emit_event("PERSON_ABSENT", {"person_id": prev_pid or "NONE"})
                self.absent_total_s += dt_s
                self.streak_s += dt_s
                self.seg_dur_s += dt_s

    def log_alert(
        self,
        alert_type: str,
        pid: str,
        front_s: float,
        score: float,
        snapshot_name: Optional[str] = None,
        clip_name: Optional[str] = None,
    ) -> None:
        row = {
            "timestamp": datetime.now().isoformat(timespec="seconds"),
            "alert_type": alert_type,
            "person_id": pid or "UNKNOWN",
            "person_front_s": round(float(front_s), 2),
            "person_front_hms": fmt_hms(front_s),
            "absent_total_s": round(self.absent_total_s, 2),
            "score": round(float(score), 4),
            "snapshot_file": snapshot_name or "",
            "clip_file": clip_name or "",
        }
        self.alerts.append(row)
        self._emit_event(f"{alert_type}_ALERT", row)

    def finalize(self, per_person_front_s: Dict[str, float], session_video_path: Optional[Path] = None) -> Dict[str, Any]:
        end_iso = datetime.now().isoformat(timespec="seconds")
        self._close_segment(end_iso)
        if self.segments:
            with (self.session_dir / "session_segments.csv").open("w", newline="", encoding="utf-8") as fh:
                writer = csv.DictWriter(fh, fieldnames=list(self.segments[0].keys()))
                writer.writeheader()
                writer.writerows(self.segments)
        if self.alerts:
            with (self.session_dir / "alerts_log.csv").open("w", newline="", encoding="utf-8") as fh:
                writer = csv.DictWriter(fh, fieldnames=list(self.alerts[0].keys()))
                writer.writeheader()
                writer.writerows(self.alerts)
        by_type = dict(Counter(a["alert_type"] for a in self.alerts))
        summary = {
            "pipeline": "ScreenGuard v3.1 (4-class)",
            "stage1_model": self.stage1_model_name,
            "started_at": self.started_iso,
            "ended_at": end_iso,
            "present_total_s": round(self.present_total_s, 2),
            "present_total_hms": fmt_hms(self.present_total_s),
            "absent_total_s": round(self.absent_total_s, 2),
            "absent_total_hms": fmt_hms(self.absent_total_s),
            "per_person_front_s": {k: round(v, 2) for k, v in per_person_front_s.items()},
            "num_segments": len(self.segments),
            "num_alerts": len(self.alerts),
            "alerts_by_type": by_type,
            "session_video": session_video_path.name if session_video_path else None,
        }
        (self.session_dir / "session_summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        self._emit_event("SESSION_END", summary)
        return summary
