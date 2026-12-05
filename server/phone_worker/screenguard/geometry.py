"""Shared bounding-box geometry, Stage 2 safe rules, 224x224 crops, 14-D pose kinematics, & smartwatch rescue."""

import math
from typing import Any, Dict, List, Optional, Sequence, Tuple
import cv2
import numpy as np

IMAGENET_MEAN = np.array([0.485, 0.456, 0.406], dtype=np.float32).reshape(1, 1, 3)
IMAGENET_STD = np.array([0.229, 0.224, 0.225], dtype=np.float32).reshape(1, 1, 3)

COCO_KP_NAMES: Tuple[str, ...] = (
    "nose", "left_eye", "right_eye", "left_ear", "right_ear",
    "left_shoulder", "right_shoulder", "left_elbow", "right_elbow",
    "left_wrist", "right_wrist", "left_hip", "right_hip",
    "left_knee", "right_knee", "left_ankle", "right_ankle",
)

SKELETON_LINKS: Tuple[Tuple[str, str], ...] = (
    ("nose", "left_eye"), ("nose", "right_eye"),
    ("left_eye", "left_ear"), ("right_eye", "right_ear"),
    ("left_shoulder", "right_shoulder"),
    ("left_shoulder", "left_elbow"), ("left_elbow", "left_wrist"),
    ("right_shoulder", "right_elbow"), ("right_elbow", "right_wrist"),
    ("left_shoulder", "left_hip"), ("right_shoulder", "right_hip"),
    ("left_hip", "right_hip"),
)


def fmt_hms(seconds: float) -> str:
    """Format seconds into a Windows-filename-safe duration string."""
    s = max(0, int(round(seconds)))
    h, rem = divmod(s, 3600)
    m, sec = divmod(rem, 60)
    return f"{h:02d}h{m:02d}m{sec:02d}s" if h > 0 else f"{m:02d}m{sec:02d}s"


def box_iou_xyxy(a: Sequence[float], b: Sequence[float]) -> float:
    ix1, iy1 = max(a[0], b[0]), max(a[1], b[1])
    ix2, iy2 = min(a[2], b[2]), min(a[3], b[3])
    inter = max(0.0, ix2 - ix1) * max(0.0, iy2 - iy1)
    if inter <= 0.0:
        return 0.0
    ua = max(1.0, (a[2] - a[0]) * (a[3] - a[1])) + max(1.0, (b[2] - b[0]) * (b[3] - b[1])) - inter
    return inter / max(1.0, ua)


def merge_unique_boxes(
    primary: List[Tuple[np.ndarray, float]],
    extras: List[Tuple[np.ndarray, float]],
    iou_thresh: float = 0.35,
) -> List[Tuple[np.ndarray, float]]:
    merged = list(primary)
    for ebox, econf in extras:
        if all(box_iou_xyxy(ebox, pbox) < iou_thresh for pbox, _ in merged):
            merged.append((ebox, econf))
    return merged


def xyxy_to_xywhn(box: Sequence[float], img_w: int, img_h: int) -> Tuple[float, float, float, float]:
    x1, y1, x2, y2 = box
    return (
        0.5 * (x1 + x2) / img_w,
        0.5 * (y1 + y2) / img_h,
        max(1.0, x2 - x1) / img_w,
        max(1.0, y2 - y1) / img_h,
    )


def extract_padded_square_crop(
    img_bgr: np.ndarray,
    x1: float,
    y1: float,
    x2: float,
    y2: float,
    expand_ratio: float = 0.35,
    out_size: int = 224,
) -> np.ndarray:
    """Create the exact 35%-expanded, zero-padded square crop resized to 224x224 for Stage 3."""
    h_img, w_img = img_bgr.shape[:2]
    bw, bh = max(1.0, float(x2 - x1)), max(1.0, float(y2 - y1))
    cx, cy = 0.5 * (x1 + x2), 0.5 * (y1 + y2)
    side = max(16, int(round((1.0 + expand_ratio) * max(bw, bh))))
    half = side // 2
    sx1, sy1 = int(round(cx)) - half, int(round(cy)) - half
    sx2, sy2 = sx1 + side, sy1 + side
    pad_l, pad_t = max(0, -sx1), max(0, -sy1)
    pad_r, pad_b = max(0, sx2 - w_img), max(0, sy2 - h_img)
    patch = img_bgr[max(0, sy1):min(h_img, sy2), max(0, sx1):min(w_img, sx2)]
    if patch.size == 0:
        patch = np.zeros((side, side, 3), dtype=np.uint8)
    elif pad_l > 0 or pad_t > 0 or pad_r > 0 or pad_b > 0:
        patch = cv2.copyMakeBorder(patch, pad_t, pad_b, pad_l, pad_r, cv2.BORDER_CONSTANT, value=(0, 0, 0))
    interp = cv2.INTER_AREA if max(patch.shape[:2]) >= out_size else cv2.INTER_CUBIC
    return cv2.resize(patch, (out_size, out_size), interpolation=interp)


def crop_bgr_to_tensor_np(crop_bgr: np.ndarray) -> np.ndarray:
    rgb = cv2.cvtColor(crop_bgr, cv2.COLOR_BGR2RGB).astype(np.float32) / 255.0
    return np.transpose((rgb - IMAGENET_MEAN) / IMAGENET_STD, (2, 0, 1)).astype(np.float32)


def find_nearest_face(
    cand_xywhn: Tuple[float, float, float, float],
    face_xywhns: Sequence[Tuple[float, float, float, float]],
    img_w: float,
    img_h: float,
) -> Optional[Tuple[float, float, float, float]]:
    if not face_xywhns:
        return None
    px, py, _, _ = cand_xywhn
    return min(face_xywhns, key=lambda fb: math.hypot((px - fb[0]) * img_w, (py - fb[1]) * img_h))


def stage2_safe_reason(
    phone_xywhn: Tuple[float, float, float, float],
    face_xywhns: Sequence[Tuple[float, float, float, float]],
    img_w: float,
    img_h: float,
) -> Optional[str]:
    """Zero-compute Stage 2 spatial rules for desk-resting and ear-call phones."""
    px, py, pw, ph = phone_xywhn
    px_ar = (ph * img_h) / max(pw * img_w, 1.0)
    if (py > 0.86 and px_ar < 0.85) or (px_ar < 0.40 and py > 0.58):
        return "SAFE: DESK REST"
    face_box = find_nearest_face(phone_xywhn, face_xywhns, img_w, img_h)
    if face_box is not None:
        fx, fy, fw, fh = face_box
        dx_norm = abs(px - fx) / max(fw, 1e-4)
        dy_norm = abs(py - fy) / max(fh, 1e-4)
        if (0.26 <= dx_norm <= 0.95 and dy_norm <= 0.38 and px_ar >= 1.25) or (
            0.45 <= dx_norm <= 1.20 and dy_norm <= 0.28 and px_ar >= 0.85
        ):
            return "SAFE: EAR CALL"
    return None


def kp_px(kps: Dict[str, Tuple[float, float, float]], name: str, img_w: float, img_h: float) -> Optional[Tuple[float, float]]:
    val = kps.get(name)
    return (val[0] * img_w, val[1] * img_h) if val is not None else None


def _joint_angle_norm(a: Optional[Tuple[float, float]], b: Optional[Tuple[float, float]], c: Optional[Tuple[float, float]]) -> float:
    if a is None or b is None or c is None:
        return 0.5
    ux, uy, vx, vy = a[0] - b[0], a[1] - b[1], c[0] - b[0], c[1] - b[1]
    nu, nv = math.hypot(ux, uy), math.hypot(vx, vy)
    if nu < 1e-4 or nv < 1e-4:
        return 0.5
    return float(math.acos(max(-1.0, min(1.0, (ux * vx + uy * vy) / (nu * nv)))) / math.pi)


def _synthesize_face_from_pose(person: Optional[Dict[str, Any]], img_w: float, img_h: float) -> Optional[Tuple[float, float, float, float]]:
    if person is None:
        return None
    kps = person["kps"]
    face_pts = [pt for nm in ("nose", "left_eye", "right_eye", "left_ear", "right_ear") if (pt := kp_px(kps, nm, img_w, img_h)) is not None]
    if not face_pts:
        return None
    xs, ys = [p[0] for p in face_pts], [p[1] for p in face_pts]
    span_x = max(xs) - min(xs)
    ls, rs = kp_px(kps, "left_shoulder", img_w, img_h), kp_px(kps, "right_shoulder", img_w, img_h)
    sw = math.hypot(ls[0] - rs[0], ls[1] - rs[1]) if (ls and rs) else max(24.0, person["bbox"][2] * img_w * 0.55)
    fw = max(18.0, span_x * 1.45 if span_x > 6.0 else sw * 0.45)
    fh = max(22.0, fw * 1.25)
    return (float(np.mean(xs)) / img_w, float(np.mean(ys)) / img_h, fw / img_w, fh / img_h)


def associate_person(
    cand_xywhn: Tuple[float, float, float, float],
    persons: List[Dict[str, Any]],
    img_w: float,
    img_h: float,
) -> Optional[Dict[str, Any]]:
    if not persons:
        return None
    cx_px, cy_px = cand_xywhn[0] * img_w, cand_xywhn[1] * img_h
    best_p, best_d = None, 1e9
    for p in persons:
        kps = p["kps"]
        anchors = [pt for nm in ("left_wrist", "right_wrist", "nose", "left_shoulder", "right_shoulder") if (pt := kp_px(kps, nm, img_w, img_h)) is not None]
        if not anchors:
            anchors = [(p["bbox"][0] * img_w, p["bbox"][1] * img_h)]
        d = min(math.hypot(cx_px - a[0], cy_px - a[1]) for a in anchors)
        if d < best_d:
            best_d, best_p = d, p
    return best_p


def find_primary_person(
    persons: List[Dict[str, Any]],
    primary_track: Optional[Dict[str, Any]],
    img_w: float,
    img_h: float,
) -> Optional[Dict[str, Any]]:
    """Match pose person closest to enrolled primary face P01 (or largest foreground person if unenrolled)."""
    if not persons:
        return None
    if primary_track is not None:
        pb = primary_track["box"]
        fcx, fcy = 0.5 * float(pb[0] + pb[2]), 0.5 * float(pb[1] + pb[3])

        def _dist(p: Dict[str, Any]) -> float:
            nose = kp_px(p["kps"], "nose", img_w, img_h)
            if nose is not None:
                return math.hypot(nose[0] - fcx, nose[1] - fcy)
            return math.hypot(p["bbox"][0] * img_w - fcx, p["bbox"][1] * img_h - fcy)

        best = min(persons, key=_dist)
        if _dist(best) < 0.25 * img_w:
            return best
    return max(persons, key=lambda p: p["bbox"][2] * p["bbox"][3])


def rescue_wrist_smartwatches(
    mobiles: List[Tuple[np.ndarray, float]],
    watches: List[Tuple[np.ndarray, float]],
    persons: List[Dict[str, Any]],
    img_w: int,
    img_h: int,
) -> Tuple[List[Tuple[np.ndarray, float]], List[Tuple[np.ndarray, float]]]:
    """Reclassify small near-square 'phone' boxes pinned along the wrist->forearm strap segment -> 'wristwatch'."""
    if not mobiles or not persons:
        return mobiles, watches
    strap_pts: List[Tuple[float, float]] = []
    for p in persons:
        kps = p["kps"]
        for w_nm, e_nm in (("left_wrist", "left_elbow"), ("right_wrist", "right_elbow")):
            w_pt = kp_px(kps, w_nm, img_w, img_h)
            if w_pt is None:
                continue
            strap_pts.append(w_pt)
            e_pt = kp_px(kps, e_nm, img_w, img_h)
            if e_pt is not None:
                for frac in (0.15, 0.30):
                    strap_pts.append((w_pt[0] + frac * (e_pt[0] - w_pt[0]), w_pt[1] + frac * (e_pt[1] - w_pt[1])))
    if not strap_pts:
        return mobiles, watches

    kept_mobiles: List[Tuple[np.ndarray, float]] = []
    out_watches = list(watches)
    for box, cf in mobiles:
        bw = max(1.0, float(box[2] - box[0]))
        bh = max(1.0, float(box[3] - box[1]))
        cx = 0.5 * float(box[0] + box[2])
        cy = 0.5 * float(box[1] + box[3])
        ar = bh / bw
        is_small_square = (max(bw, bh) <= 0.10 * img_w) and (0.50 <= ar <= 1.75)
        on_strap = any(abs(cx - wx) <= 0.80 * bw and abs(cy - wy) <= 0.80 * bh for wx, wy in strap_pts)
        if is_small_square and on_strap:
            if all(box_iou_xyxy(box, wb) < 0.30 for wb, _ in out_watches):
                out_watches.append((box, cf))
        else:
            kept_mobiles.append((box, cf))
    return kept_mobiles, out_watches


def compute_14d_kinematic_vector(
    cand_xywhn: Tuple[float, float, float, float],
    face_xywhns: Sequence[Tuple[float, float, float, float]],
    persons: List[Dict[str, Any]],
    img_w: float,
    img_h: float,
) -> np.ndarray:
    img_w, img_h = max(1.0, float(img_w)), max(1.0, float(img_h))
    px, py, pw, ph = cand_xywhn
    px_px, py_px, pw_px, ph_px = px * img_w, py * img_h, pw * img_w, ph * img_h
    person = associate_person(cand_xywhn, persons, img_w, img_h)
    face_box = find_nearest_face(cand_xywhn, face_xywhns, img_w, img_h) or _synthesize_face_from_pose(person, img_w, img_h)
    if face_box is not None:
        fx, fy, fw, fh = face_box
        fx_px, fy_px = fx * img_w, fy * img_h
        fw_px, fh_px = max(1.0, fw * img_w), max(1.0, fh * img_h)
        f1 = float(np.clip((px_px - fx_px) / fw_px, -5.0, 5.0))
        f2 = float(np.clip((py_px - fy_px) / fh_px, -5.0, 5.0))
        f3 = float(np.clip(math.hypot(f1, f2), 0.0, 7.0))
        f6 = float(np.clip((pw_px * ph_px) / (fw_px * fh_px), 0.0, 5.0))
    else:
        f1, f2, f3, f6 = 0.0, 0.5, 0.5, 0.25
    f4 = float(np.clip(ph_px / max(pw_px, 1.0), 0.1, 6.0))
    f5 = float(np.clip(pw * ph, 0.0, 1.0))
    f7 = float(np.clip(py, 0.0, 1.0))

    if person is not None:
        kps = person["kps"]
        ls, rs = kp_px(kps, "left_shoulder", img_w, img_h), kp_px(kps, "right_shoulder", img_w, img_h)
        le, re = kp_px(kps, "left_elbow", img_w, img_h), kp_px(kps, "right_elbow", img_w, img_h)
        lw, rw = kp_px(kps, "left_wrist", img_w, img_h), kp_px(kps, "right_wrist", img_w, img_h)
        nose = kp_px(kps, "nose", img_w, img_h)
        if ls and rs:
            s_mid_px = (0.5 * (ls[0] + rs[0]), 0.5 * (ls[1] + rs[1]))
            ds_px = max(16.0, math.hypot(ls[0] - rs[0], ls[1] - rs[1]))
        elif ls or rs:
            s_mid_px = ls or rs
            ds_px = max(20.0, person["bbox"][2] * img_w * 0.55)
        else:
            s_mid_px = (person["bbox"][0] * img_w, (person["bbox"][1] - 0.12 * person["bbox"][3]) * img_h)
            ds_px = max(20.0, person["bbox"][2] * img_w * 0.55)
        wrist_pairs = []
        if lw is not None:
            wrist_pairs.append((math.hypot(lw[0] - px_px, lw[1] - py_px), lw, le))
        if rw is not None:
            wrist_pairs.append((math.hypot(rw[0] - px_px, rw[1] - py_px), rw, re))
        wrist_pairs.sort(key=lambda t: t[0])
        if wrist_pairs:
            d_near, w_act, e_act = wrist_pairs[0]
            f8 = float(np.clip(d_near / ds_px, 0.0, 5.0))
            f9 = float(np.clip((s_mid_px[1] - w_act[1]) / ds_px, -3.0, 3.0))
            f10 = float(np.clip((wrist_pairs[1][0] / ds_px) if len(wrist_pairs) > 1 else 2.5, 0.0, 5.0))
            f13 = float(np.clip(((e_act[1] - w_act[1]) / ds_px) if e_act is not None else 0.0, -3.0, 3.0))
        else:
            f8, f9, f10, f13 = 2.0, 0.0, 2.5, 0.0
        f11, f12 = _joint_angle_norm(ls, le, lw), _joint_angle_norm(rs, re, rw)
        f14 = float(np.clip(((nose[1] - s_mid_px[1]) / ds_px) if nose is not None else -0.45, -2.0, 2.0))
    else:
        f8, f9, f10, f11, f12, f13, f14 = 2.0, 0.0, 2.5, 0.5, 0.5, 0.0, -0.45

    vec = np.array([f1, f2, f3, f4, f5, f6, f7, f8, f9, f10, f11, f12, f13, f14], dtype=np.float32)
    return np.nan_to_num(vec, nan=0.0, posinf=5.0, neginf=-5.0)
