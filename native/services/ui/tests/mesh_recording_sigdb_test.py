#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Verify the renderer's real graph destructor and Vulkan backend dispatch table offline.
Pass explicit copies of the measured clients or servers. No game or driver calls.
"""
import copy
import json
import os
from pathlib import Path
import struct
import sys

root = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(root / "tools/sigport"))
from peimg import Image
from sigdb_check import Resolver

parts = root / "sigdb/symbols/client.d"
mesh = json.loads((parts / "mesh-recording.json").read_text())
depth = json.loads((parts / "mesh-depth.json").read_text())
preview = json.loads((parts / "character-preview.json").read_text())
assert set(mesh["constants"]) == set().union(*(v["constants"] for v in mesh["features"].values()))
for entry in ("MeshBuffer", "MeshPipelineCreate", "MeshLayoutCreate", "GraphClose", "MeshObjectRelease"):
    assert "render/" + entry in mesh["features"]["render.mesh_device"]["symbols"]

for exe in map(Path, sys.argv[1:]):
    image = Image(exe)
    found, values, features = Resolver(image, copy.deepcopy(mesh)).run()
    early, dims, stages = Resolver(image, copy.deepcopy(depth)).run()
    if "server" in exe.name.lower() or str(exe) == os.getenv("KILN_SERVER_EXE"):
        assert not any(features.values())
        assert not any(stages.values())
        print(exe.parent.name, "no mesh recorder")
        continue
    assert all(features.values()), (exe, [k for k, m in found.items() if not m["ok"]])
    if "26430625" in exe.parent.name:
        assert not stages["render.mesh_depth"] and not stages["render.mesh_motion"]
    else:
        assert all(stages.values()), (exe, [k for k, m in early.items() if not m["ok"]])
        assert dims["mesh/input.motion"]["value"] == 48 and dims["mesh/input.exposure"]["value"] == 160
        assert dims["mesh/state.viewport"]["value"] == 168 and dims["mesh/state.half"]["value"] == 544
        assert dims["mesh/state.depth_index"]["value"] == 2128
        print(exe.parent.name, "checked selector, viewport, exposure, motion and half depth")
    p, constants, _ = Resolver(image, copy.deepcopy(preview)).run()
    vtable = p["preview/VulkanBackendVtable"]["rva"]
    assert vtable
    for offset, fn in [(56, "MeshLayoutCreate"), (64, "MeshPipelineCreate")]:
        function = struct.unpack_from("<Q", image.img, vtable + offset)[0] - image.base
        assert function == found["render/" + fn]["rva"], (exe, fn, hex(function))
    assert found["mesh/CloseImage"]["rva"] == p["preview/ImageRelease"]["rva"]
    assert values["mesh/graph.textures"]["value"] == constants["preview/owner.textures"]["value"]
    assert values["mesh/backend.vulkan"]["value"] == constants["preview/backend.vulkan"]["value"]
    assert values["mesh/graph.buffers"]["value"] != values["mesh/graph.textures"]["value"]
    print(exe.parent.name, "checked both backend slots, image drops, texture and buffer tables")
