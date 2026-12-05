"""Configuration loading and package-relative path resolution for ScreenGuard v3.1."""

from pathlib import Path
from typing import Any, Dict, Union
import yaml


PACKAGE_ROOT = Path(__file__).resolve().parent.parent


def load_config(config_path: Union[str, Path, None] = None) -> Dict[str, Any]:
    """Load YAML config and resolve all relative model/output paths against PACKAGE_ROOT."""
    cfg_file = Path(config_path) if config_path else (PACKAGE_ROOT / "config.yaml")
    if not cfg_file.is_absolute():
        cfg_file = (PACKAGE_ROOT / cfg_file).resolve()
    cfg = yaml.safe_load(cfg_file.read_text(encoding="utf-8"))

    base_dir = cfg_file.parent
    for key, rel_val in list(cfg.get("models", {}).items()):
        p = Path(rel_val)
        cfg["models"][key] = str(p if p.is_absolute() else (base_dir / p).resolve())

    out_p = Path(cfg["recording"]["output_dir"])
    if not out_p.is_absolute():
        out_p = (base_dir / out_p).resolve()
    cfg["recording"]["output_dir"] = str(out_p)
    cfg["_package_root"] = str(base_dir)
    return cfg
