"""ScreenGuard AI v3.1 — 4-Class Multi-Gadget Detection & Primary Face Session SDK."""

import os

# Must be set before torch/cv2 load on Windows to avoid OpenMP & Conv-BN DLL conflicts
os.environ.setdefault("KMP_DUPLICATE_LIB_OK", "TRUE")

from .config import load_config
from .engine import ScreenGuardEngine
from .face_session import StreakGate

__version__ = "3.1.0"
__all__ = ["ScreenGuardEngine", "StreakGate", "load_config", "__version__"]
