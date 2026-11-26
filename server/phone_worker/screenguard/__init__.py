"""ScreenGuard standalone real-time capture detection and face-session tracking package."""

from .config import load_config
from .engine import ScreenGuardEngine

__all__ = ["ScreenGuardEngine", "load_config"]
