#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Builds hit-shapes-lab's assets on your machine with no game data: generates a 15-joint rigged figure
(models/figure.glb) and cooks blocks/creatures.json (including 24 joint-attached hitShapes with 0 attachment slots).

    python3 mods/tests/hit-shapes-lab/build-assets.py
"""
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent.parent
(HERE / "models").mkdir(exist_ok=True)
subprocess.check_call([sys.executable, str(ROOT / "tools/modelcook/samples/rigged_figure.py"), str(HERE / "models/figure.glb")])
subprocess.check_call([sys.executable, str(ROOT / "tools/animcook/animcook.py"), "recipe", str(HERE / "assets/cook.json"), "--update-manifest"])
