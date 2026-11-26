"""Stage 1 Detection, Pose Extraction, Stage 2 Spatial Filters, and Stage 3 Fusion (PyTorch + ONNX)."""

import json
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Tuple
import cv2
import numpy as np

from .geometry import (
    COCO_KP_NAMES,
    compute_14d_kinematic_vector,
    crop_bgr_to_tensor_np,
    extract_padded_square_crop,
    merge_unique_boxes,
    stage2_safe_reason,
    xyxy_to_xywhn,
)


def _install_torchvision_cuda_nms_shim() -> None:
    """Fall back to CPU NMS when torchvision lacks a CUDA NMS kernel while keeping YOLO on GPU."""
    import torchvision

    ops = torchvision.ops
    orig_nms = ops.nms
    if getattr(orig_nms, "_screenguard_cuda_nms_shim", False):
        return

    def _safe_nms(boxes, scores, iou_threshold):
        if boxes.is_cuda:
            try:
                return orig_nms(boxes, scores, iou_threshold)
            except (NotImplementedError, RuntimeError):
                return orig_nms(boxes.cpu(), scores.cpu(), iou_threshold).to(boxes.device)
        return orig_nms(boxes, scores, iou_threshold)

    _safe_nms._screenguard_cuda_nms_shim = True
    ops.nms = _safe_nms


def build_dual_branch_fusion_net(backbone_name: str, kin_dim: int = 14):
    """Instantiate DualBranchFusionNet cleanly inside PyTorch without downloading weights."""
    import torch
    import torch.nn as nn
    from torchvision import models

    class DualBranchFusionNet(nn.Module):
        def __init__(self, backbone_name: str = "convnext_tiny", kin_dim: int = 14):
            super().__init__()
            self.backbone_name = backbone_name
            if backbone_name == "convnext_tiny":
                net = models.convnext_tiny(weights=None)
                vis_dim = net.classifier[2].in_features
                net.classifier = nn.Identity()
                self.visual_backbone = net
            elif backbone_name == "resnet34":
                net = models.resnet34(weights=None)
                vis_dim = net.fc.in_features
                net.fc = nn.Identity()
                self.visual_backbone = net
            else:
                raise ValueError(f"Unsupported backbone: {backbone_name}")

            self.vis_proj = nn.Sequential(
                nn.Flatten(), nn.Linear(vis_dim, 128), nn.LayerNorm(128), nn.GELU(), nn.Dropout(0.25)
            )
            self.kin_mlp = nn.Sequential(
                nn.Linear(kin_dim, 64), nn.LayerNorm(64), nn.GELU(), nn.Dropout(0.15),
                nn.Linear(64, 64), nn.LayerNorm(64), nn.GELU(),
            )
            self.fusion_head = nn.Sequential(
                nn.Linear(128 + 64, 64), nn.LayerNorm(64), nn.GELU(), nn.Dropout(0.25), nn.Linear(64, 1)
            )

        def forward(self, img: torch.Tensor, kin: torch.Tensor) -> torch.Tensor:
            v = self.vis_proj(self.visual_backbone(img))
            k = self.kin_mlp(kin)
            return self.fusion_head(torch.cat([v, k], dim=1)).squeeze(1)

    return DualBranchFusionNet(backbone_name=backbone_name, kin_dim=kin_dim)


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


class CapturePipeline:
    """Unified Stage 1 -> Stage 2 -> Stage 3 detector supporting PyTorch (.pt) and ONNX Runtime (.onnx)."""

    def __init__(self, cfg: Dict[str, Any]):
        self.cfg = cfg
        mcfg = cfg["models"]
        dcfg = cfg["detection"]
        self.use_fallback = bool(dcfg.get("use_coco_fallback", True))
        self.stage1_conf = float(dcfg["stage1_conf"])
        self.coco_phone_conf = float(dcfg["coco_phone_conf"])
        self.stage1_imgsz = int(dcfg["stage1_imgsz"])
        self.pose_imgsz = int(dcfg["pose_imgsz"])
        self.pose_kpt_conf = float(dcfg["pose_kpt_conf"])
        self.crop_expand_ratio = float(dcfg["crop_expand_ratio"])
        self.crop_size = int(dcfg["crop_size"])

        backend = cfg.get("backend", "auto").lower()
        onnx_ready = all(
            Path(mcfg[k]).exists()
            for k in ("stage1_onnx", "pose_onnx", "stage3_onnx", "stage3_onnx_config")
        )
        if backend == "auto":
            try:
                import onnxruntime as ort
                has_ort_gpu = "CUDAExecutionProvider" in ort.get_available_providers()
                try:
                    import torch
                    has_torch_gpu = torch.cuda.is_available()
                except Exception:
                    has_torch_gpu = False
                req_dev = cfg.get("device", "auto")
                # Prefer GPU execution: use ONNX if ORT has CUDA (or if no Torch CUDA exists), else keep Torch CUDA
                if onnx_ready and (has_ort_gpu or req_dev == "cpu" or not has_torch_gpu):
                    backend = "onnx"
                else:
                    backend = "pt"
            except ImportError:
                backend = "pt"
        self.backend = backend

        if self.backend == "onnx":
            self._init_onnx(cfg)
        else:
            self._init_pytorch(cfg)

        self.alert_thresh = max(float(cfg["alerts"]["threshold"]), float(self.ckpt_tau))

    def _init_pytorch(self, cfg: Dict[str, Any]) -> None:
        import torch
        from ultralytics import YOLO

        _install_torchvision_cuda_nms_shim()
        req_dev = cfg.get("device", "auto")
        self.torch = torch
        self.device = torch.device(("cuda:0" if torch.cuda.is_available() else "cpu") if req_dev == "auto" else req_dev)
        self.yolo_device = "cuda:0" if self.device.type == "cuda" else "cpu"
        self.use_amp = (self.device.type == "cuda")

        mcfg = cfg["models"]
        self.stage1_model = YOLO(mcfg["stage1_pt"])
        self.pose_model = YOLO(mcfg["pose_pt"])
        coco_p = Path(mcfg["coco_mobile_pt"])
        self.coco_model = YOLO(str(coco_p)) if coco_p.exists() else None

        ckpt = torch.load(mcfg["stage3_pt"], map_location=self.device, weights_only=False)
        self.kin_mean = np.asarray(ckpt["kin_mean"], dtype=np.float32)
        kin_std = np.asarray(ckpt["kin_std"], dtype=np.float32)
        self.kin_std_safe = np.where(kin_std < 1e-6, 1.0, kin_std).astype(np.float32)
        self.ckpt_tau = float(ckpt.get("optimal_threshold", 0.50))

        self.fusion_model = build_dual_branch_fusion_net(ckpt["backbone"], len(ckpt["kin_features"])).to(self.device)
        self.fusion_model.load_state_dict(ckpt["model_state_dict"])
        self.fusion_model.eval()

        dummy = np.zeros((480, 640, 3), dtype=np.uint8)
        self.stage1_model.predict(dummy, imgsz=self.stage1_imgsz, device=self.yolo_device, verbose=False)
        self.pose_model.predict(dummy, imgsz=self.pose_imgsz, device=self.yolo_device, verbose=False)
        if self.coco_model is not None:
            self.coco_model.predict(dummy, imgsz=640, classes=[67], device=self.yolo_device, verbose=False)
        with torch.no_grad():
            self.fusion_model(
                torch.zeros((1, 3, self.crop_size, self.crop_size), device=self.device),
                torch.zeros((1, len(self.kin_mean)), device=self.device),
            )

    def _init_onnx(self, cfg: Dict[str, Any]) -> None:
        import onnxruntime as ort

        avail = ort.get_available_providers()
        req_dev = cfg.get("device", "auto")
        if req_dev == "cpu" or "CUDAExecutionProvider" not in avail:
            providers = ["CPUExecutionProvider"]
        else:
            providers = ["CUDAExecutionProvider", "CPUExecutionProvider"]

        mcfg = cfg["models"]
        self.ort_stage1 = ort.InferenceSession(mcfg["stage1_onnx"], providers=providers)
        self.ort_pose = ort.InferenceSession(mcfg["pose_onnx"], providers=providers)
        coco_onnx = Path(mcfg["coco_mobile_onnx"])
        self.ort_coco = ort.InferenceSession(str(coco_onnx), providers=providers) if coco_onnx.exists() else None
        self.ort_fusion = ort.InferenceSession(mcfg["stage3_onnx"], providers=providers)

        s3_cfg = json.loads(Path(mcfg["stage3_onnx_config"]).read_text(encoding="utf-8"))
        self.kin_mean = np.asarray(s3_cfg["kin_mean"], dtype=np.float32)
        kin_std = np.asarray(s3_cfg["kin_std"], dtype=np.float32)
        self.kin_std_safe = np.where(kin_std < 1e-6, 1.0, kin_std).astype(np.float32)
        self.ckpt_tau = float(s3_cfg.get("optimal_threshold", 0.50))

    @staticmethod
    def _extract_pose_persons_and_faces_pt(pose_res, img_w: int, img_h: int, kpt_conf: float) -> Tuple[List[Dict], List[Tuple[np.ndarray, float]]]:
        persons, pose_faces = [], []
        if pose_res.keypoints is None or len(pose_res.keypoints.xyn) == 0:
            return persons, pose_faces
        xyn = pose_res.keypoints.xyn.detach().cpu().numpy()
        data_px = pose_res.keypoints.data.detach().cpu().numpy()
        confs = pose_res.keypoints.conf.detach().cpu().numpy() if pose_res.keypoints.conf is not None else np.ones(xyn.shape[:2], dtype=np.float32)
        boxes_xywhn = pose_res.boxes.xywhn.detach().cpu().numpy() if (pose_res.boxes is not None and len(pose_res.boxes) > 0) else np.zeros((len(xyn), 4), dtype=np.float32)
        for p_idx in range(len(xyn)):
            kps = {}
            for k_idx, name in enumerate(COCO_KP_NAMES):
                kx, ky, kc = float(xyn[p_idx, k_idx, 0]), float(xyn[p_idx, k_idx, 1]), float(confs[p_idx, k_idx])
                if kc >= kpt_conf and not (kx <= 1e-4 and ky <= 1e-4):
                    kps[name] = (kx, ky, kc)
            pb = boxes_xywhn[p_idx]
            persons.append({"bbox": (float(pb[0]), float(pb[1]), float(pb[2]), float(pb[3])), "kps": kps})

            head = data_px[p_idx, :5]
            vis = head[head[:, 2] >= kpt_conf]
            if len(vis) >= 2 and any(head[k, 2] >= kpt_conf for k in (0, 1, 2)):
                vx1, vy1 = vis[:, :2].min(axis=0)
                vx2, vy2 = vis[:, :2].max(axis=0)
                span = max(float(vx2 - vx1), float(vy2 - vy1), 36.0)
                pad_x = 0.72 * span if len(vis) >= 4 else 1.05 * span
                cx, cy = 0.5 * float(vx1 + vx2), 0.5 * float(vy1 + vy2)
                fx1, fy1 = max(0.0, cx - pad_x), max(0.0, cy - 1.05 * span)
                fx2, fy2 = min(float(img_w), cx + pad_x), min(float(img_h), cy + 1.05 * span)
                if fx2 > fx1 + 10 and fy2 > fy1 + 10:
                    pose_faces.append((np.array([fx1, fy1, fx2, fy2], dtype=np.float32), float(vis[:, 2].mean())))
        return persons, pose_faces

    def _run_onnx_yolo_detect(self, session, raw_frame: np.ndarray, conf_thresh: float, target_classes: Sequence[int]) -> List[Tuple[np.ndarray, float, int]]:
        in_meta = session.get_inputs()[0]
        in_h = int(in_meta.shape[2]) if isinstance(in_meta.shape[2], int) else self.stage1_imgsz
        in_w = int(in_meta.shape[3]) if isinstance(in_meta.shape[3], int) else self.stage1_imgsz
        img_h, img_w = raw_frame.shape[:2]
        tensor, r, (dw, dh) = _letterbox(raw_frame, (in_h, in_w))
        raw_out = session.run(None, {in_meta.name: tensor})[0][0]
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
        for cid in set(cids.tolist()):
            m = cids == cid
            for ki in _nms_xyxy(boxes[m], scores[m], conf_thresh):
                out.append((boxes[m][ki], float(scores[m][ki]), int(cid)))
        return out

    def _run_onnx_pose(self, raw_frame: np.ndarray) -> Tuple[List[Dict], List[Tuple[np.ndarray, float]]]:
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
            return [], []
        boxes = _scale_boxes_from_letterbox(preds[keep, :4], r, dw, dh, img_w, img_h)
        kept = preds[keep]
        persons, pose_faces = [], []
        for idx in _nms_xyxy(boxes, scores[keep], 0.25):
            bx1, by1, bx2, by2 = boxes[idx]
            pb = xyxy_to_xywhn((bx1, by1, bx2, by2), img_w, img_h)
            kpt_raw = kept[idx, 5:].reshape(17, 3)
            kps = {}
            head_pts = []
            for k_idx, name in enumerate(COCO_KP_NAMES):
                px = float(np.clip((kpt_raw[k_idx, 0] - dw) / r, 0.0, img_w))
                py = float(np.clip((kpt_raw[k_idx, 1] - dh) / r, 0.0, img_h))
                kc = float(kpt_raw[k_idx, 2])
                if kc >= self.pose_kpt_conf and not (px <= 1.0 and py <= 1.0):
                    kps[name] = (px / img_w, py / img_h, kc)
                    if k_idx < 5:
                        head_pts.append((k_idx, px, py, kc))
            persons.append({"bbox": pb, "kps": kps})
            if len(head_pts) >= 2 and any(k in (0, 1, 2) for k, _, _, _ in head_pts):
                xs = [p[1] for p in head_pts]
                ys = [p[2] for p in head_pts]
                span = max(max(xs) - min(xs), max(ys) - min(ys), 36.0)
                pad_x = 0.72 * span if len(head_pts) >= 4 else 1.05 * span
                cx, cy = 0.5 * (min(xs) + max(xs)), 0.5 * (min(ys) + max(ys))
                fx1, fy1 = max(0.0, cx - pad_x), max(0.0, cy - 1.05 * span)
                fx2, fy2 = min(float(img_w), cx + pad_x), min(float(img_h), cy + 1.05 * span)
                if fx2 > fx1 + 10 and fy2 > fy1 + 10:
                    pose_faces.append((np.array([fx1, fy1, fx2, fy2], dtype=np.float32), float(np.mean([p[3] for p in head_pts]))))
        return persons, pose_faces

    def detect_and_classify(
        self,
        raw_frame: np.ndarray,
        yunet_faces: List[Dict[str, Any]],
        imgsz_override: Optional[int] = None,
    ) -> Dict[str, Any]:
        h, w = raw_frame.shape[:2]
        cur_imgsz = int(imgsz_override or self.stage1_imgsz)
        faces, mobiles = [], []

        if self.backend == "onnx":
            for box, conf, cid in self._run_onnx_yolo_detect(self.ort_stage1, raw_frame, self.stage1_conf, (0, 1)):
                (faces if cid == 0 else mobiles).append((box, conf))
            persons, pose_faces = self._run_onnx_pose(raw_frame)
            if self.use_fallback:
                faces = merge_unique_boxes(faces, pose_faces, iou_thresh=0.25)
                if self.ort_coco is not None:
                    coco_mobs = [(b, c) for b, c, _ in self._run_onnx_yolo_detect(self.ort_coco, raw_frame, self.coco_phone_conf, (67,))]
                    mobiles = merge_unique_boxes(mobiles, coco_mobs, iou_thresh=0.35)
        else:
            res1 = self.stage1_model.predict(raw_frame, imgsz=cur_imgsz, conf=self.stage1_conf, device=self.yolo_device, verbose=False)[0]
            if res1.boxes is not None and len(res1.boxes) > 0:
                for box, conf, cid in zip(res1.boxes.xyxy.detach().cpu().numpy(), res1.boxes.conf.detach().cpu().numpy(), res1.boxes.cls.detach().cpu().numpy().astype(int)):
                    (faces if cid == 0 else mobiles).append((box, float(conf)))
            pres = self.pose_model.predict(raw_frame, imgsz=self.pose_imgsz, conf=0.25, device=self.yolo_device, verbose=False)[0]
            persons, pose_faces = self._extract_pose_persons_and_faces_pt(pres, w, h, self.pose_kpt_conf)
            if self.use_fallback:
                faces = merge_unique_boxes(faces, pose_faces, iou_thresh=0.25)
                if self.coco_model is not None:
                    cres = self.coco_model.predict(raw_frame, imgsz=640, conf=self.coco_phone_conf, classes=[67], device=self.yolo_device, verbose=False)[0]
                    if cres.boxes is not None and len(cres.boxes) > 0:
                        coco_mobs = [(b, float(c)) for b, c in zip(cres.boxes.xyxy.detach().cpu().numpy(), cres.boxes.conf.detach().cpu().numpy())]
                        mobiles = merge_unique_boxes(mobiles, coco_mobs, iou_thresh=0.35)

        all_faces_geom = merge_unique_boxes(faces, [(r["box"], r["conf"]) for r in yunet_faces], iou_thresh=0.25)
        face_xywhns = [xyxy_to_xywhn(b, w, h) for b, _ in all_faces_geom]

        stage3_indices, img_tensors, kin_vectors, kin_raw_list = [], [], [], []
        mobile_outcomes: List[Tuple[str, str, float]] = [("", "", 0.0)] * len(mobiles)
        kin_debug: Dict[int, Tuple[float, np.ndarray]] = {}

        for idx, (box, _) in enumerate(mobiles):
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

        frame_max_prob = 0.0
        if stage3_indices:
            img_np = np.stack(img_tensors).astype(np.float32)
            kin_np = np.stack(kin_vectors).astype(np.float32)
            if self.backend == "onnx":
                in_names = [inp.name for inp in self.ort_fusion.get_inputs()]
                logits = self.ort_fusion.run(None, {in_names[0]: img_np, in_names[1]: kin_np})[0].reshape(-1)
                probs = 1.0 / (1.0 + np.exp(-np.clip(logits, -40.0, 40.0)))
            else:
                with self.torch.no_grad(), self.torch.amp.autocast("cuda", enabled=self.use_amp):
                    logits = self.fusion_model(self.torch.from_numpy(img_np).to(self.device), self.torch.from_numpy(kin_np).to(self.device))
                    probs = self.torch.sigmoid(logits).detach().cpu().numpy().reshape(-1)

            for idx, p_cap, kv_raw in zip(stage3_indices, probs, kin_raw_list):
                p_val = float(p_cap)
                frame_max_prob = max(frame_max_prob, p_val)
                status = "ACTIVE" if p_val >= self.alert_thresh else "PASSIVE"
                mobile_outcomes[idx] = (status, f"{status} p={p_val:.2f}", p_val)
                kin_debug[idx] = (p_val, kv_raw)

        return {
            "persons": persons,
            "mobiles": mobiles,
            "mobile_outcomes": mobile_outcomes,
            "kin_debug": kin_debug,
            "frame_max_prob": frame_max_prob,
            "imgsz": cur_imgsz,
        }
