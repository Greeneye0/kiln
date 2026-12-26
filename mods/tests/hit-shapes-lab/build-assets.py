#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Builds hit-shapes-lab's assets with no game data needed on a server: generates a 15-joint rigged figure
(models/figure.glb) and cooks blocks/creatures.json (including 24 joint-attached hitShapes with 0 attachment slots).

    python3 mods/tests/hit-shapes-lab/build-assets.py             # full cook (client + server if game is installed)
    python3 mods/tests/hit-shapes-lab/build-assets.py --no-game   # server-only cook with bundled reflection (no game data)
"""
import json
import subprocess
import sys
import uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent.parent
(HERE / "models").mkdir(exist_ok=True)
subprocess.check_call([sys.executable, str(ROOT / "tools/modelcook/samples/rigged_figure.py"), str(HERE / "models/figure.glb")])

extra = list(sys.argv[1:])
if "--no-game" in extra:
    extra = [a for a in extra if a != "--no-game"]
    subprocess.check_call([
        sys.executable, str(ROOT / "tools/animcook/animcook.py"),
        "--no-game", "recipe", str(HERE / "assets/cook.json"),
        "--update-manifest", "--no-dispatch", *extra,
    ])
    # Dedicated-server model sidecar matching modelcook's server_side() output (zero game files): gives Kiln.Blocks
    # the deterministic model GUID, matching skeleton GUID, and figure bounding box without rendering meshes.
    graph = json.loads((HERE / "assets/cooked/hs-moves.graph.json").read_text())
    model_guid = str(uuid.uuid5(uuid.NAMESPACE_URL, "kiln:hit-shapes-lab:models/figure.glb"))
    sidecar = {
        "format": 1,
        "tool": "modelcook",
        "guid": model_guid,
        "name": "models/figure.glb",
        "skeleton": graph["skeleton"],
        "boundingBox": {"min": {"x": -0.6, "y": 0.0, "z": -0.4}, "max": {"x": 0.6, "y": 2.0, "z": 0.4}},
        "skipped": "server",
    }
    (HERE / "assets/cooked/models_figure.model.json").write_text(json.dumps(sidecar, indent=1) + "\n")
else:
    subprocess.check_call([
        sys.executable, str(ROOT / "tools/animcook/animcook.py"),
        "recipe", str(HERE / "assets/cook.json"),
        "--update-manifest", *extra,
    ])
