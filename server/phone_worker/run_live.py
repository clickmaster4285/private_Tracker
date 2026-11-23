"""Standalone CLI launcher for ScreenGuard live monitoring."""

import argparse
import json
from screenguard import ScreenGuardEngine


def main() -> None:
    parser = argparse.ArgumentParser(description="ScreenGuard Standalone Live Monitor")
    parser.add_argument("--config", default="config.yaml", help="Path to config.yaml")
    parser.add_argument("--camera", type=int, default=None, help="Webcam index override")
    parser.add_argument("--backend", choices=["auto", "pt", "onnx"], default=None, help="Inference backend")
    parser.add_argument("--output-dir", default=None, help="Session output root folder override")
    parser.add_argument("--headless", action="store_true", help="Run without OpenCV preview window")
    parser.add_argument("--print-events", action="store_true", help="Print session/alert JSON events to stdout")
    args = parser.parse_args()

    on_event = (lambda ev: print(json.dumps(ev), flush=True)) if args.print_events else None
    engine = ScreenGuardEngine(
        config_path=args.config,
        output_dir=args.output_dir,
        backend_override=args.backend,
        on_event=on_event,
    )
    summary = engine.run_webcam(camera_index=args.camera, show_ui=not args.headless)
    print("\n=== Session Summary ===")
    print(json.dumps(summary, indent=2))


if __name__ == "__main__":
    main()
