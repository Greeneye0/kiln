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
preview = json.loads((parts / "character-preview.json").read_text())
assert set(mesh["constants"]) == set(mesh["features"]["render.mesh_device"]["constants"])
for entry in ("MeshBuffer", "MeshPipelineCreate", "MeshLayoutCreate", "GraphClose", "MeshObjectRelease"):
    assert "render/" + entry in mesh["features"]["render.mesh_device"]["symbols"]

for exe in map(Path, sys.argv[1:]):
    image = Image(exe)
    found, values, features = Resolver(image, copy.deepcopy(mesh)).run()
    if "server" in exe.name.lower() or str(exe) == os.getenv("KILN_SERVER_EXE"):
        assert not features["render.mesh_device"]
        print(exe.parent.name, "no mesh recorder")
        continue
    assert features["render.mesh_device"], (exe, [k for k, m in found.items() if not m["ok"]])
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
