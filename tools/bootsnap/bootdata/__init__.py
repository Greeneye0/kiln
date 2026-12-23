# SPDX-License-Identifier: MIT
"""The boot game-data snapshot producer (tools/bootsnap/bootsnap.py): live.py (the live reader's JSON of a blob), kinds.py
(the four kinds), snapshot.py (key, files, reuse)."""
import sys
from pathlib import Path

_KFC = Path(__file__).resolve().parents[2] / "kfc"
if _KFC.is_dir() and str(_KFC) not in sys.path:
    sys.path.insert(0, str(_KFC))
