"""Pure ONNX Runtime 4-Class Detector (Stage 1 YOLO26x v3.1 + Pose + Mouse Veto + P01 Wrist-Zoom + Stage 3 Fusion).

Zero PyTorch or Ultralytics dependency required at runtime!
"""

import json
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Tuple
import cv2
import numpy as np
import onnxruntime as ort

from .geometry import (
    COCO_KP_NAMES,
    box_iou_xyxy,
    compute_14d_kinematic_vector,
    crop_bgr_to_tensor_np,
    extract_padded_square_crop,
    find_primary_person,
    kp_px,
    merge_unique_boxes,
    rescue_wrist_smartwatches,
    stage2_safe_reason,
    xyxy_to_xywhn,
)


def _letterbox(img_bgr: np.ndarray, new_shape: Tuple[int, int]) -> Tuple[np.ndarray, float, Tuple[float, float]]:
    h, w = img_bgr.shape[:2]
    nh, nw = int(new_shape[0]), int(new_shape[1])
    r = min(nh / h, nw / w)
    rw, rh = int(round(w * r)), int(round(h * r))
    dw, dh = (nw - rw) * 0.5, (nh - rh) * 0.5
    resized = cv2.resize(img_bgr, (rw, rh), interpolation=cv2.INTER_LINEAR)
    top, bottom = int(round(dh - 0.1)), int(round(dh + 0.1))
    left, right = int(round(dw - 0.1)), int(round(dw + 0.1))
    padded = cv2.copyMakeBorder(resized, top, bottom, left, right, cv2.BORDER_CONSTANT, value=(114, 114, 114))
    rgb = cv2.cvtColor(padded, cv2.COLOR_BGR2RGB).astype(np.float32) / 255.0
    tensor = np.expand_dims(np.transpose(rgb, (2, 0, 1)), axis=0).astype(np.float32)
    return tensor, r, (dw, dh)


def _scale_boxes_from_letterbox(xywh: np.ndarray, r: float, dw: float, dh: float, img_w: int, img_h: int) -> np.ndarray:
    cx, cy, bw, bh = xywh[:, 0], xywh[:, 1], xywh[:, 2], xywh[:, 3]
    x1 = np.clip((cx - 0.5 * bw - dw) / r, 0.0, img_w)
    y1 = np.clip((cy - 0.5 * bh - dh) / r, 0.0, img_h)
    x2 = np.clip((cx + 0.5 * bw - dw) / r, 0.0, img_w)
    y2 = np.clip((cy + 0.5 * bh - dh) / r, 0.0, img_h)
    return np.stack([x1, y1, x2, y2], axis=1).astype(np.float32)


def _nms_xyxy(boxes: np.ndarray, scores: np.ndarray, conf_thresh: float, iou_thresh: float = 0.45) -> List[int]:
    if len(boxes) == 0:
        return []
    xywh = [[float(b[0]), float(b[1]), float(b[2] - b[0]), float(b[3] - b[1])] for b in boxes]
    idx = cv2.dnn.NMSBoxes(xywh, scores.tolist(), float(conf_thresh), float(iou_thresh))
    return [int(i) for i in np.array(idx).reshape(-1)] if len(idx) > 0 else []


class MultiGadgetDetector:
    """Pure ONNX Runtime 4-class detector: Face, Phone (Stage 2/3), Wristwatch, & Earbuds."""

    CLASS_NAMES = {0: "face", 1: "phone", 2: "wristwatch", 3: "earbuds"}

    def __init__(self, cfg: Dict[str, Any]):
        self.cfg = cfg
        mcfg = cfg["models"]
        dcfg = cfg["detection"]
        acfg = cfg["alerts"]

        self.backend = "onnx"
        avail = ort.get_available_providers()
        req_dev = str(cfg.get("device", "auto")).lower()
        if req_dev == "cpu" or "CUDAExecutionProvider" not in avail:
            self.providers = ["CPUExecutionProvider"]
            self.device_label = "cpu"
        else:
            self.providers = ["CUDAExecutionProvider", "CPUExecutionProvider"]
            self.device_label = "cuda:0"

        ccfg = dcfg["class_conf"]
        self.class_conf: Dict[int, float] = {
            0: float(ccfg.get("face", 0.28)),
            1: float(ccfg.get("phone", 0.28)),
            2: float(ccfg.get("wristwatch", 0.20)),
            3: float(ccfg.get("earbuds", 0.25)),
        }
        self.stage1_min_conf = float(dcfg.get("stage1_min_conf", 0.10))
        self.stage1_imgsz = int(dcfg.get("stage1_imgsz", 640))
        self.pose_imgsz = int(dcfg.get("pose_imgsz", 480))
        self.pose_kpt_conf = float(dcfg.get("pose_kpt_conf", 0.25))
        self.mouse_veto_enabled = bool(dcfg.get("mouse_veto_enabled", True))
        self.mouse_veto_conf = float(dcfg.get("mouse_veto_conf", 0.25))
        self.watch_wrist_zoom = bool(dcfg.get("watch_wrist_zoom", True))
        self.wrist_zoom_conf = float(dcfg.get("wrist_zoom_conf", 0.25))
        self.crop_expand_ratio = float(dcfg.get("crop_expand_ratio", 0.35))
        self.crop_size = int(dcfg.get("crop_size", 224))

        for k in ("stage1_onnx", "stage3_onnx", "stage3_onnx_config", "pose_onnx"):
            assert Path(mcfg[k]).exists(), f"Missing ONNX model/config [{k}]: {mcfg[k]}"

        self.stage1_path = Path(mcfg["stage1_onnx"])
        self.ort_stage1 = ort.InferenceSession(str(self.stage1_path), providers=self.providers)
        self.ort_pose = ort.InferenceSession(str(mcfg["pose_onnx"]), providers=self.providers)
        self.ort_fusion = ort.InferenceSession(str(mcfg["stage3_onnx"]), providers=self.providers)

        veto_p = Path(mcfg.get("coco_veto_onnx", ""))
        self.ort_veto = (
            ort.InferenceSession(str(veto_p), providers=self.providers)
            if (self.mouse_veto_enabled and veto_p.exists())
            else None
        )

        s3_cfg = json.loads(Path(mcfg["stage3_onnx_config"]).read_text(encoding="utf-8"))
        self.kin_features = s3_cfg["kin_features"]
        self.kin_mean = np.asarray(s3_cfg["kin_mean"], dtype=np.float32)
        kin_std = np.asarray(s3_cfg["kin_std"], dtype=np.float32)
        self.kin_std_safe = np.where(kin_std < 1e-6, 1.0, kin_std).astype(np.float32)
        self.phone_alert_thresh = max(float(acfg.get("phone_threshold", 0.50)), float(s3_cfg.get("optimal_threshold", 0.50)))

        # Warmup ONNX sessions
        dummy = np.zeros((480, 640, 3), dtype=np.uint8)
        _ = self._run_onnx_yolo_detect(self.ort_stage1, dummy, self.stage1_min_conf, (0, 1, 2, 3))
        _ = self._run_onnx_pose(dummy)
        if self.ort_veto is not None:
            _ = self._run_onnx_yolo_detect(self.ort_veto, dummy, 0.25, (64, 67))
        f_ins = [inp.name for inp in self.ort_fusion.get_inputs()]
        _ = self.ort_fusion.run(
            None,
            {
                f_ins[0]: np.zeros((1, 3, self.crop_size, self.crop_size), dtype=np.float32),
                f_ins[1]: np.zeros((1, len(self.kin_features)), dtype=np.float32),
            },
        )

    def _run_onnx_yolo_detect(
        self,
        session: ort.InferenceSession,
        raw_frame: np.ndarray,
        conf_thresh: float,
        target_classes: Sequence[int],
    ) -> List[Tuple[np.ndarray, float, int]]:
        in_meta = session.get_inputs()[0]
        in_h = int(in_meta.shape[2]) if isinstance(in_meta.shape[2], int) else self.stage1_imgsz
        in_w = int(in_meta.shape[3]) if isinstance(in_meta.shape[3], int) else self.stage1_imgsz
        img_h, img_w = raw_frame.shape[:2]
        tensor, r, (dw, dh) = _letterbox(raw_frame, (in_h, in_w))
        raw_out = session.run(None, {in_meta.name: tensor})[0][0]

        # Handle both [4+nc, N] (YOLO11 & fused YOLO26x export) and [N, 6] end2end format
        if raw_out.ndim == 2 and raw_out.shape[1] == 6 and raw_out.shape[0] <= 1000:
            out: List[Tuple[np.ndarray, float, int]] = []
            for row in raw_out:
                x1, y1, x2, y2, sc, cid = float(row[0]), float(row[1]), float(row[2]), float(row[3]), float(row[4]), int(row[5])
                if sc < conf_thresh or cid not in target_classes:
                    continue
                bx1 = float(np.clip((x1 - dw) / r, 0.0, img_w))
                by1 = float(np.clip((y1 - dh) / r, 0.0, img_h))
                bx2 = float(np.clip((x2 - dw) / r, 0.0, img_w))
                by2 = float(np.clip((y2 - dh) / r, 0.0, img_h))
                if bx2 > bx1 + 2 and by2 > by1 + 2:
                    out.append((np.array([bx1, by1, bx2, by2], dtype=np.float32), sc, cid))
            return out

        preds = raw_out.T if raw_out.shape[0] < raw_out.shape[1] else raw_out  # [N, 4 + nc]
        cls_scores = preds[:, 4:]
        cls_ids = np.argmax(cls_scores, axis=1)
        max_scores = cls_scores[np.arange(len(preds)), cls_ids]
        keep = (max_scores >= conf_thresh) & np.isin(cls_ids, target_classes)
        if not np.any(keep):
            return []
        boxes = _scale_boxes_from_letterbox(preds[keep, :4], r, dw, dh, img_w, img_h)
        scores, cids = max_scores[keep], cls_ids[keep]
        out = []
        for cid in sorted(set(cids.tolist())):
            m = cids == cid
            for ki in _nms_xyxy(boxes[m], scores[m], conf_thresh):
                out.append((boxes[m][ki], float(scores[m][ki]), int(cid)))
        return out

    def _run_onnx_pose(self, raw_frame: np.ndarray) -> List[Dict[str, Any]]:
        in_meta = self.ort_pose.get_inputs()[0]
        in_h = int(in_meta.shape[2]) if isinstance(in_meta.shape[2], int) else self.pose_imgsz
        in_w = int(in_meta.shape[3]) if isinstance(in_meta.shape[3], int) else self.pose_imgsz
        img_h, img_w = raw_frame.shape[:2]
        tensor, r, (dw, dh) = _letterbox(raw_frame, (in_h, in_w))
        raw_out = self.ort_pose.run(None, {in_meta.name: tensor})[0][0]
        preds = raw_out.T if raw_out.shape[0] < raw_out.shape[1] else raw_out  # [N, 56]
        scores = preds[:, 4]
        keep = scores >= 0.25
        if not np.any(keep):
            return []
        boxes = _scale_boxes_from_letterbox(preds[keep, :4], r, dw, dh, img_w, img_h)
        kept = preds[keep]
        persons: List[Dict[str, Any]] = []
        for idx in _nms_xyxy(boxes, scores[keep], 0.25):
            bx1, by1, bx2, by2 = boxes[idx]
            pb = xyxy_to_xywhn((bx1, by1, bx2, by2), img_w, img_h)
            kpt_raw = kept[idx, 5:].reshape(17, 3)
            kps: Dict[str, Tuple[float, float, float]] = {}
            for k_idx, name in enumerate(COCO_KP_NAMES):
                px = float(np.clip((kpt_raw[k_idx, 0] - dw) / r, 0.0, img_w))
                py = float(np.clip((kpt_raw[k_idx, 1] - dh) / r, 0.0, img_h))
                kc = float(kpt_raw[k_idx, 2])
                if kc >= self.pose_kpt_conf and not (px <= 1.0 and py <= 1.0):
                    kps[name] = (px / img_w, py / img_h, kc)
            persons.append({"bbox": pb, "kps": kps})
        return persons

    def _run_pose_wrist_zoom_watches(
        self,
        raw_frame: np.ndarray,
        primary_person: Optional[Dict[str, Any]],
        existing_watches: List[Tuple[np.ndarray, float]],
        img_w: int,
        img_h: int,
        crop_size: int = 224,
    ) -> List[Tuple[np.ndarray, float]]:
        if primary_person is None:
            return existing_watches
        kps = primary_person["kps"]
        half = crop_size // 2
        out = list(existing_watches)
        for w_nm, e_nm in (("left_wrist", "left_elbow"), ("right_wrist", "right_elbow")):
            w_pt = kp_px(kps, w_nm, img_w, img_h)
            if w_pt is None:
                continue
            cx, cy = w_pt
            e_pt = kp_px(kps, e_nm, img_w, img_h)
            if e_pt is not None:
                cx = cx + 0.15 * (e_pt[0] - cx)
                cy = cy + 0.15 * (e_pt[1] - cy)
            x1 = max(0, int(round(cx)) - half)
            y1 = max(0, int(round(cy)) - half)
            x2 = min(img_w, x1 + crop_size)
            y2 = min(img_h, y1 + crop_size)
            x1 = max(0, x2 - crop_size)
            y1 = max(0, y2 - crop_size)
            patch = raw_frame[y1:y2, x1:x2]
            ph, pw = patch.shape[:2]
            if ph < 64 or pw < 64:
                continue
            for box, cf, cid in self._run_onnx_yolo_detect(self.ort_stage1, patch, self.wrist_zoom_conf, (1, 2)):
                bw, bh = float(box[2] - box[0]), float(box[3] - box[1])
                if bw > 0.65 * pw or bh > 0.65 * ph:
                    continue
                is_watch = (cid == 2)
                if (not is_watch) and (cid == 1) and (cf >= 0.30):
                    bcx, bcy = 0.5 * float(box[0] + box[2]), 0.5 * float(box[1] + box[3])
                    ar_z = bh / max(1.0, bw)
                    centered = (0.22 * pw <= bcx <= 0.78 * pw) and (0.22 * ph <= bcy <= 0.78 * ph)
                    if centered and (0.55 <= ar_z <= 1.65) and (max(bw, bh) <= 0.50 * min(pw, ph)):
                        is_watch = True
                if not is_watch:
                    continue
                full_box = np.array([box[0] + x1, box[1] + y1, box[2] + x1, box[3] + y1], dtype=np.float32)
                if all(box_iou_xyxy(full_box, wb) < 0.30 for wb, _ in out):
                    out.append((full_box, cf))
        return out

    def _veto_mouse_boxes(self, raw_frame: np.ndarray, mobiles: List[Tuple[np.ndarray, float]]) -> List[bool]:
        if (not mobiles) or (not self.mouse_veto_enabled) or (self.ort_veto is None):
            return [False] * len(mobiles)
        coco_mice, coco_phones = [], []
        for vb, vcf, vcid in self._run_onnx_yolo_detect(self.ort_veto, raw_frame, 0.20, (64, 67)):
            if vcid == 64:
                coco_mice.append((vb, vcf))
            elif vcid == 67:
                coco_phones.append((vb, vcf))
        flags = []
        for mbox, _ in mobiles:
            best_mouse = max((mc for mb, mc in coco_mice if box_iou_xyxy(mbox, mb) >= 0.25), default=0.0)
            best_cphone = max((pc for pb, pc in coco_phones if box_iou_xyxy(mbox, pb) >= 0.25), default=0.0)
            flags.append(best_mouse >= self.mouse_veto_conf and best_mouse > best_cphone)
        return flags

    def detect_and_classify(
        self,
        raw_frame: np.ndarray,
        yunet_faces: List[Dict[str, Any]],
        primary_track: Optional[Dict[str, Any]],
        imgsz_override: Optional[int] = None,
        need_pose_overlay: bool = False,
        watch_alerts_enabled: bool = True,
    ) -> Dict[str, Any]:
        h, w = raw_frame.shape[:2]

        # 1. Unified 4-class Stage 1 YOLO26x v3.1 (Pure ONNX Runtime)
        faces, mobiles, watches, earbuds = [], [], [], []
        for box, cf, cid in self._run_onnx_yolo_detect(self.ort_stage1, raw_frame, self.stage1_min_conf, (0, 1, 2, 3)):
            if cf < self.class_conf.get(cid, 0.28):
                continue
            if cid == 0:
                faces.append((box, cf))
            elif cid == 1:
                mobiles.append((box, cf))
            elif cid == 2:
                watches.append((box, cf))
            elif cid == 3:
                earbuds.append((box, cf))

        # 2. Pose keypoints (Pure ONNX Runtime)
        persons: List[Dict[str, Any]] = []
        if mobiles or need_pose_overlay or (watch_alerts_enabled and self.watch_wrist_zoom):
            persons = self._run_onnx_pose(raw_frame)

        # 3. Forearm-segment smartwatch rescue + P01 pose wrist-zoom assist
        if watch_alerts_enabled:
            mobiles, watches = rescue_wrist_smartwatches(mobiles, watches, persons, w, h)
            if self.watch_wrist_zoom and (not watches):
                p01_person = find_primary_person(persons, primary_track, w, h)
                watches = self._run_pose_wrist_zoom_watches(raw_frame, p01_person, watches, w, h)

        yunet_pairs = [(r["box"], r["conf"]) for r in yunet_faces]
        all_faces_geom = merge_unique_boxes(faces, yunet_pairs, iou_thresh=0.25)
        face_xywhns = [xyxy_to_xywhn(b, w, h) for b, _ in all_faces_geom]

        # 4. Phone routing: On-demand COCO Mouse Veto -> Stage 2 Safe Rules -> Stage 3 ONNX Fusion
        mouse_flags = self._veto_mouse_boxes(raw_frame, mobiles)
        stage3_indices, img_tensors, kin_vectors, kin_raw_list = [], [], [], []
        mobile_outcomes: List[Tuple[str, str, float]] = [("SAFE", "SAFE", 0.0)] * len(mobiles)
        kin_debug: Dict[int, Tuple[float, np.ndarray]] = {}

        for idx, ((box, _), is_mouse) in enumerate(zip(mobiles, mouse_flags)):
            if is_mouse:
                mobile_outcomes[idx] = ("SAFE", "SAFE: MOUSE", 0.0)
                continue
            cand_xywhn = xyxy_to_xywhn(box, w, h)
            safe_tag = stage2_safe_reason(cand_xywhn, face_xywhns, w, h)
            if safe_tag is not None:
                mobile_outcomes[idx] = ("SAFE", safe_tag, 0.0)
            else:
                crop = extract_padded_square_crop(raw_frame, box[0], box[1], box[2], box[3], self.crop_expand_ratio, self.crop_size)
                kin_raw = compute_14d_kinematic_vector(cand_xywhn, face_xywhns, persons, w, h)
                kin_std = ((kin_raw - self.kin_mean) / self.kin_std_safe).astype(np.float32)
                stage3_indices.append(idx)
                img_tensors.append(crop_bgr_to_tensor_np(crop))
                kin_vectors.append(kin_std)
                kin_raw_list.append(kin_raw)

        frame_max_phone_prob = 0.0
        if stage3_indices:
            img_np = np.stack(img_tensors).astype(np.float32)
            kin_np = np.stack(kin_vectors).astype(np.float32)
            in_names = [inp.name for inp in self.ort_fusion.get_inputs()]
            logits = self.ort_fusion.run(None, {in_names[0]: img_np, in_names[1]: kin_np})[0].reshape(-1)
            probs = 1.0 / (1.0 + np.exp(-np.clip(logits, -40.0, 40.0)))
            for idx, p_cap, kv_raw in zip(stage3_indices, probs, kin_raw_list):
                p_val = float(p_cap)
                frame_max_phone_prob = max(frame_max_phone_prob, p_val)
                status = "ACTIVE" if p_val >= self.phone_alert_thresh else "PASSIVE"
                mobile_outcomes[idx] = (status, f"{status} p={p_val:.2f}", p_val)
                kin_debug[idx] = (p_val, kv_raw)

        return {
            "imgsz": self.stage1_imgsz,
            "faces": faces,
            "mobiles": mobiles,
            "mobile_outcomes": mobile_outcomes,
            "watches": watches,
            "earbuds": earbuds,
            "persons": persons,
            "kin_debug": kin_debug,
            "frame_max_phone_prob": frame_max_phone_prob,
            "max_watch_conf": max((cf for _, cf in watches), default=0.0),
            "max_earbuds_conf": max((cf for _, cf in earbuds), default=0.0),
        }
