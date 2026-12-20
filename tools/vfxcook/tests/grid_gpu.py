#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Transparent materials through the game's own Grid fragment shader on a real GPU: headless, no game running, nothing but this process on the device.

    KILN_GAME=<game folder> python3 tools/vfxcook/tests/grid_gpu.py [--device NAME] [--out DIR]

Needs the game's files (read only), glslc and a Vulkan driver. It builds transparent materials with kiln-vfxcook, puts their 40-byte
GridRfxRenderMaterial records in a g_rfxMaterials buffer the way the game's loader does (stride 40, no handles: the record holds numbers only),
and draws a full-screen triangle with the fragment shader of GridRfx_Transparent_GpuCulling2_Instanced behind a small vertex shader of its own
that hands it what the game's Grid vertex shader does: a flat material index at location 0 and world X/Z at location 1 (here -6..6 m across
the image). Then it reads the colour target back, blending off, so the numbers are what the stock shader wrote for Kiln's record or that it
killed the pixel.

What this shows: the record Kiln writes is one the stock shader draws, a faint grid in the material's tint, 1 m lines and stronger 5 m lines in
world X/Z, nothing between them; the tag in the sizes' low bits changes nothing visible; two tints stay two tints. That is the fallback a
transparent material has when no surface hook runs.
What it can't show: the game's loader or Grid pool accepting the record, the game's vertex shader reading the half-float meshes, culling
sending the draw to this pipeline, blending with the scene, or the building grid's own records. Exit code 0 means every check held.
"""
import argparse
import ctypes
import json
import os
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
ROOT = HERE.parents[2]
SHADERS = ROOT / "native" / "services" / "vfx" / "shaders"
sys.path.insert(0, str(SHADERS / "test"))

ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
ap.add_argument("--device", default="NVIDIA")
ap.add_argument("--out", help="where PNGs go; default $KILN_OUT/grid-gpu")
args = ap.parse_args()

KILN_OUT = Path(os.environ.get("KILN_OUT", Path(tempfile.gettempdir()) / "kiln-vfx-gpu"))
KILN_OUT.mkdir(parents=True, exist_ok=True)
subprocess.run([str(SHADERS / "gpu" / "build.sh")], check=True, capture_output=True, env={**os.environ, "KILN_OUT": str(KILN_OUT)})

import gpu  # noqa: E402
from test_vfxcook import Mod, cook  # noqa: E402

PIPELINE = "GridRfx_Transparent_GpuCulling2_Instanced"
SIZE = 256
METRES = 6.0          # world X/Z runs -METRES..METRES across the image
SENTINEL = -1.0       # the clear alpha: a pixel that still has it was killed (or never written)
VK = {"R16G16B16A16_sfloat": 97, "D32_sfloat": 126}
VS = """#version 450
layout(location = 0) flat out uint o0;
layout(location = 1) out vec2 o1;
void main() {
    vec2 uv = vec2((gl_VertexIndex << 1) & 2, gl_VertexIndex & 2);
    gl_Position = vec4(uv * 2.0 - 1.0, 0.5, 1.0);
    o0 = uint(gl_InstanceIndex);                 // the material: the draw's firstInstance
    o1 = (uv * 2.0 - 1.0) * %(metres)s;          // world X/Z, metres
}
""" % {"metres": f"{METRES:.1f}"}


def to_linear(v):
    return v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4


def linear_of(hex_colour):
    return tuple(to_linear(int(hex_colour[i:i + 2], 16) / 255) for i in (1, 3, 5))


failures = 0


def check(what, ok, detail=""):
    global failures
    print(f"{'PASS' if ok else 'FAIL'} {what}{': ' + detail if detail else ''}", flush=True)
    if not ok:
        failures += 1


WARM, COLD = "#ff8040", "#2080ff"
tmp = tempfile.TemporaryDirectory()
spv = struct.pack("<5I", 0x07230203, 0x00010500, 0, 1, 0)
mods = [Mod(tmp.name, mod, None, raw_doc=json.dumps({"format": 1, "materials": {name: {"kind": "transparent", "tint": tint, "shader": "s.spv"}}}), files={"s.spv": spv})
        for mod, name, tint in (("a", "warm", WARM), ("b", "warm", WARM), ("c", "cold", COLD))]
c = cook(*mods, tmp=tmp.name)
assert not c.report["errors"], c.report["errors"]
records = {(m["mod"], m["name"]): m for m in c.report["materials"]}
words = [records[("a", "warm")]["record"], records[("b", "warm")]["record"], records[("c", "cold")]["record"]]
check("three records with three tags", len({tuple(w) for w in words}) == 3, str([records[k]["tag"] for k in (("a", "warm"), ("b", "warm"), ("c", "cold"))]))
# The same colours with the stock pattern's sizes and no tag: what the tag must not change.
untagged = list(words[0])
untagged[0], untagged[1] = struct.unpack("<2I", struct.pack("<2f", 0.5, 0.9))
words.append(untagged)

dev = gpu.Gpu(args.device)
lib = dev.lib
lib.vg_graphics_pipeline.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_size_t, ctypes.c_char_p, ctypes.c_char_p, ctypes.c_size_t, ctypes.c_char_p,
                                     ctypes.c_int, ctypes.POINTER(ctypes.c_int), ctypes.POINTER(ctypes.c_int), ctypes.c_int, ctypes.c_int, ctypes.c_int,
                                     ctypes.c_int, ctypes.c_int, ctypes.POINTER(ctypes.c_double)]
lib.vg_image.argtypes = [ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32, ctypes.c_int, ctypes.c_char_p]
lib.vg_cmd_render.argtypes = [ctypes.c_int, ctypes.POINTER(ctypes.c_int), ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_uint32, ctypes.c_uint32,
                              ctypes.POINTER(ctypes.c_float)]
gpc = gpu.GpcLayouts()
renderer = "renderer/renderer.gpc"
g = gpc.gpc[renderer]
p = next(x for x in g["rasterPipelines"] if x["name"] == PIPELINE)
layout_name = g["pipelineLayouts"][p["pipelineLayoutIndex"]]["debugName"]
layout, names, _, _ = gpc.build(dev, renderer, layout_name, 0)
fs = gpc.module(renderer, p["fsShaderCode"])
print(f"{PIPELINE}: layout {layout_name}, fragment shader {len(fs)} bytes", flush=True)
assert "g_rfxMaterials" in names, sorted(names)
mat_id, mats = dev.buffer(40 * len(words))
for i, w in enumerate(words):
    mats[40 * i:40 * (i + 1)] = struct.pack("<10I", *w)
dev.ok(lib.vg_bind_buffer(layout, names["g_rfxMaterials"][0], names["g_rfxMaterials"][1], mat_id), "g_rfxMaterials")

src, vs_path = KILN_OUT / "grid_gpu.vert", KILN_OUT / "grid_gpu.vert.spv"
src.write_text(VS)
subprocess.run(["glslc", "--target-env=vulkan1.2", "-fshader-stage=vertex", str(src), "-o", str(vs_path)], check=True)
vs = vs_path.read_bytes()
fm = (ctypes.c_int * 1)(VK["R16G16B16A16_sfloat"])
blend = (ctypes.c_int * 5)(0, 0, 0, 0, 0)   # off: the shader's own output, not a blend of it
ms = ctypes.c_double()
pipe = dev.ok(lib.vg_graphics_pipeline(layout, bytes(vs), len(vs), b"main", bytes(fs), len(fs), b"fs_main", 1, fm, blend, VK["D32_sfloat"], 7, 0, 0, 0, ctypes.byref(ms)),
              "pipeline")
color = dev.ok(lib.vg_image(SIZE, SIZE, 1, VK["R16G16B16A16_sfloat"], 8, 1, None), "target")
depth = dev.ok(lib.vg_image(SIZE, SIZE, 1, VK["D32_sfloat"], 4, 2, None), "depth")
index_id, index = dev.buffer(16)
index[:6] = struct.pack("<3H", 0, 1, 2)
indirect_id, indirect = dev.buffer(20)


def draw(material):
    struct.pack_into("<IIIiI", indirect, 0, 3, 1, 0, 0, material)   # indexCount, instanceCount, firstIndex, vertexOffset, firstInstance
    cs = (ctypes.c_int * 1)(color)
    clear = (ctypes.c_float * 4)(0.25, 0.5, 0.75, SENTINEL)
    dev.begin()
    dev.ok(lib.vg_cmd_render(1, cs, depth, pipe, layout, index_id, indirect_id, 1, 20, clear), "render")
    dev.submit()
    out = (ctypes.c_uint8 * (SIZE * SIZE * 8))()
    dev.ok(lib.vg_read_image(color, out), "read")
    raw = bytes(out)
    return [struct.unpack_from("<4e", raw, 8 * i) for i in range(SIZE * SIZE)]


def world(px):
    return ((px + 0.5) / SIZE * 2 - 1) * METRES


def at(img, x, y):
    return img[y * SIZE + x]


def written(v):
    return v[3] != SENTINEL


def frac_to_line(w):
    return abs(w - round(w))


images = [draw(i) for i in range(len(words))]
warm_a, warm_b, cold, plain = images

# 1. the pattern: something drawn on the 1 m lines, nothing half way between them, in both X and Z (away from the axis lines at 0)
for label, img in (("warm (mod a)", warm_a), ("cold (mod c)", cold)):
    drawn = [(x, y) for y in range(SIZE) for x in range(SIZE) if written(at(img, x, y))]
    check(f"{label}: the stock shader draws Kiln's record (pixels not killed)", len(drawn) > 0, f"{len(drawn)} of {SIZE * SIZE}")
    check(f"{label}: and kills most of the area between the lines", len(drawn) < SIZE * SIZE * 0.6, f"{len(drawn)} drawn")
    far = [(x, y) for x, y in drawn if min(frac_to_line(world(x)), frac_to_line(world(y))) > 0.3]
    check(f"{label}: nothing drawn 0.3 m or more from every grid line", not far, f"{len(far)} pixels, e.g. {far[:3]}")
    for axis, pick in (("X", lambda k, other: (k, other)), ("Z", lambda k, other: (other, k))):
        other = min(range(SIZE), key=lambda q: abs(world(q) - 2.5))   # half way between lines on the other axis
        hits = []
        for line in (1, 2, 3, 4, 5, -3):
            near = [k for k in range(SIZE) if abs(world(k) - line) < 0.15]
            hits.append(any(written(at(img, *pick(k, other))) for k in near))
        check(f"{label}: drawn on every 1 m line along {axis} (1..5 and -3 m)", all(hits), str(hits))

# 2. the colour: the record's premultiplied tint, so colour over alpha is the material's linear tint wherever it is drawn (off the axes)
for label, img, tint in (("warm", warm_a, WARM), ("cold", cold, COLD)):
    want = linear_of(tint)
    worst, n = 0.0, 0
    for y in range(SIZE):
        for x in range(SIZE):
            v = at(img, x, y)
            if not written(v) or v[3] < 0.05 or abs(world(x)) < 0.75 or abs(world(y)) < 0.75:
                continue
            n += 1
            worst = max(worst, max(abs(v[k] / v[3] - want[k]) for k in range(3)))
    check(f"{label}: colour / alpha is the tint, linear {tuple(round(k, 3) for k in want)}", n > 0 and worst < 0.03, f"{n} pixels, worst {worst:.4f}")

# 3. every fifth line is stronger (color1, alpha 0.75 against 0.5)
row = min(range(SIZE), key=lambda q: abs(world(q) - 2.5))


def peak(img, line):
    return max((at(img, k, row)[3] for k in range(SIZE) if abs(world(k) - line) < 0.15 and written(at(img, k, row))), default=0.0)


check("the 5 m line is stronger than the 1 m and 2 m lines", peak(warm_a, 5) > max(peak(warm_a, 1), peak(warm_a, 2)) + 0.05,
      f"alpha {peak(warm_a, 5):.3f} against {peak(warm_a, 1):.3f}, {peak(warm_a, 2):.3f}")

# 4. the tag is invisible: tag 1, tag 2 and no tag draw the same pixels, the same colours to half-float precision
for label, img in (("tag of mod b", warm_b), ("no tag", plain)):
    mask = sum(1 for a, b in zip(warm_a, img) if written(a) != written(b))
    diff = max((max(abs(a[k] - b[k]) for k in range(4)) for a, b in zip(warm_a, img) if written(a) and written(b)), default=0.0)
    check(f"the same tint with the {label}: the same pixels drawn", mask == 0, f"{mask} differ")
    check(f"the same tint with the {label}: the same colours", diff <= 2e-3, f"worst {diff:.5f}")

# 5. two tints stay two
check("two materials of two mods draw in their own colours", any(abs(a[0] - b[0]) > 0.05 for a, b in zip(warm_a, cold) if written(a) and written(b) and a[3] > 0.05))

res = Path(args.out) if args.out else KILN_OUT / "grid-gpu"
res.mkdir(parents=True, exist_ok=True)
try:
    from PIL import Image
    for label, img in (("warm", warm_a), ("cold", cold)):
        px = bytearray()
        for v in img:
            a = max(0.0, v[3]) if written(v) else 0.0
            px += bytes(int(max(0.0, min(1.0, (v[k] if written(v) else 0.0) + (1 - a) * 0.1)) ** (1 / 2.2) * 255) for k in range(3)) + b"\xff"
        Image.frombytes("RGBA", (SIZE, SIZE), bytes(px)).convert("RGB").save(res / f"grid_{label}_{args.device}.png")
    print("wrote", res, flush=True)
except ImportError:
    pass

print(f"{'all checks held' if failures == 0 else str(failures) + ' checks failed'} on {dev.info}", flush=True)
lib.vg_shutdown()
sys.exit(1 if failures else 0)
