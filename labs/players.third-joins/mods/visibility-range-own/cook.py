#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Cooks this mod's body and animation into OUT, without the game's files. VisibilityRangeOwn.csproj runs it while it builds.

    python3 cook.py OUT
"""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import uuid

HERE = Path(__file__).resolve().parent
TOOLS = HERE.parents[3] / "tools"

out = Path(sys.argv[1]).resolve()
shutil.rmtree(out, ignore_errors=True)
for folder in ("models", "assets", "blocks"):
    (out / folder).mkdir(parents=True)
shutil.copyfile(HERE / "kiln.mod.json", out / "kiln.mod.json")
shutil.copyfile(HERE / "blocks/creatures.json", out / "blocks/creatures.json")
(out / "assets/cook.json").write_text(json.dumps({"format": 1, "tool": "animcook", "out": "cooked", "steps": []}) + "\n", encoding="utf-8")
python = [sys.executable, "-B"]
subprocess.check_call([*python, str(TOOLS / "modelcook/samples/rigged_figure.py"), str(out / "models/figure.glb")])
subprocess.check_call([*python, str(TOOLS / "animcook/animcook.py"), "--no-game", "recipe", str(out / "assets/cook.json"), "--update-manifest", "--no-dispatch"])
# What a server gets of a cooked model: its name, its skeleton and its size. The mesh is for players' games, and no player has one here.
graph = json.loads((out / "assets/cooked/vr-moves.graph.json").read_text(encoding="utf-8"))
(out / "assets/cooked/models_figure.model.json").write_text(json.dumps({
    "format": 1, "tool": "modelcook", "guid": str(uuid.uuid5(uuid.NAMESPACE_URL, "kiln:visibility-range-own:models/figure.glb")), "name": "models/figure.glb",
    "skeleton": graph["skeleton"], "boundingBox": {"min": {"x": -0.6, "y": 0.0, "z": -0.4}, "max": {"x": 0.6, "y": 2.0, "z": 0.4}}, "skipped": "server",
}, indent=1) + "\n", encoding="utf-8")
