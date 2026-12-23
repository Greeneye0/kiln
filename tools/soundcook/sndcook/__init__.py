# SPDX-License-Identifier: MIT
"""soundcook internals: the PCM pipeline (pcm, native), Keen sound resources (res), recipe runner and checks."""
import sys
from pathlib import Path

_KFC = Path(__file__).resolve().parents[2] / "kfc"
if _KFC.is_dir() and str(_KFC) not in sys.path:
    sys.path.insert(0, str(_KFC))
