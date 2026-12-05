"""1-Command Developer Verification Script — tests pure ONNX Runtime (zero PyTorch/Ultralytics!) on all 6 models."""

import argparse
import shutil
import sys
import tempfile
from pathlib import Path
import numpy as np

from screenguard import ScreenGuardEngine, __version__, load_config


def main() -> None:
    parser = argparse.ArgumentParser(description="ScreenGuard v3.1 Pure-ONNX Smoke Test")
    parser.add_argument("--device", default=None, help="Optional device override (auto, cuda, cpu)")
    args = parser.parse_args()

    print(f"=== ScreenGuard AI v{__version__} Pure-ONNX Handover Smoke Test ===")
    cfg = load_config()
    for key in ("stage1_onnx", "stage3_onnx", "stage3_onnx_config", "pose_onnx", "coco_veto_onnx", "yunet_onnx", "sface_onnx"):
        p = Path(cfg["models"][key])
        assert p.exists(), f"Missing bundled ONNX artifact [{key}]: {p}"
        print(f"  [OK] {key:18s} -> {p.name} ({p.stat().st_size / 1e6:.2f} MB)")

    tmp_out = Path(tempfile.mkdtemp(prefix="sg_v3_onnx_smoke_"))
    try:
        events = []
        engine = ScreenGuardEngine(output_dir=tmp_out, device_override=args.device, on_event=events.append)
        engine.recorder.record_session = False

        # Verify ZERO PyTorch / Ultralytics needed at runtime!
        assert "torch" not in sys.modules, "Unexpected PyTorch import in pure ONNX mode!"
        assert "ultralytics" not in sys.modules, "Unexpected Ultralytics import in pure ONNX mode!"
        print("  [OK] Pure ONNX Runtime confirmed (torch & ultralytics NOT imported!)")

        blank = np.zeros((720, 1280, 3), dtype=np.uint8)
        ann, status = engine.process_frame(blank)
        assert ann.shape == blank.shape
        required_keys = {
            "pipeline", "stage1_model", "session_state", "primary_id",
            "alert_active", "active_alerts", "phone_alert_active",
            "watch_alert_active", "earbuds_alert_active", "detections", "fps",
        }
        missing = required_keys - set(status.keys())
        assert not missing, f"Missing telemetry keys: {missing}"
        print(f"  [OK] Engine process_frame() -> backend={engine.detector.backend} | device={engine.detector.device_label} | model={status['stage1_model']}")

        updated = engine.update_alert_config(watch_conf=0.22, phone_threshold=0.55)
        assert updated["watch_conf"] == 0.22 and updated["phone_threshold"] == 0.55
        print(f"  [OK] Dynamic config update -> {updated}")

        summary = engine.close()
        assert summary["pipeline"] == "ScreenGuard v3.1 (4-class)"
        assert len(events) >= 2
        print(f"  [OK] Session finalize & JSONL events ({len(events)} events)")
    finally:
        shutil.rmtree(tmp_out, ignore_errors=True)

    print("\nALL PURE-ONNX SMOKE TESTS PASSED! Ready for developer integration.")


if __name__ == "__main__":
    main()
