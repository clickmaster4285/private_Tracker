"""Standalone CLI launcher for ScreenGuard AI v3.1 (4-Class Multi-Gadget Live Monitor)."""

import argparse
import json
from screenguard import ScreenGuardEngine


def main() -> None:
    parser = argparse.ArgumentParser(description="ScreenGuard AI v3.1 Standalone Live Monitor")
    parser.add_argument("--config", default="config.yaml", help="Path to config.yaml")
    parser.add_argument("--camera", type=int, default=None, help="Webcam index override")
    parser.add_argument("--output-dir", default=None, help="Session output root folder override")
    parser.add_argument("--headless", action="store_true", help="Run without OpenCV preview window")
    parser.add_argument("--print-events", action="store_true", help="Print JSON session/alert events to stdout")
    parser.add_argument("--no-watch", action="store_true", help="Disable wristwatch alerts")
    parser.add_argument("--no-earbuds", action="store_true", help="Disable earbuds alerts")
    parser.add_argument("--no-wrist-zoom", action="store_true", help="Disable P01 pose wrist-zoom assist")
    args = parser.parse_args()

    on_event = (lambda ev: print(json.dumps(ev), flush=True)) if args.print_events else None
    engine = ScreenGuardEngine(
        config_path=args.config,
        output_dir=args.output_dir,
        on_event=on_event,
    )
    if args.no_watch or args.no_earbuds or args.no_wrist_zoom:
        engine.update_alert_config(
            watch_enabled=False if args.no_watch else None,
            earbuds_enabled=False if args.no_earbuds else None,
            wrist_zoom=False if args.no_wrist_zoom else None,
        )

    summary = engine.run_webcam(camera_index=args.camera, show_ui=not args.headless)
    print("\n=== ScreenGuard v3.1 Session Summary ===")
    print(json.dumps(summary, indent=2))


if __name__ == "__main__":
    main()
