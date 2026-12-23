#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""DecalBlock through the game's own DeferredLighting shader on a real GPU: headless, no game running, nothing but this process on the device.

    KILN_GAME=<client folder> python3 tools/vfxcook/tests/decal_gpu.py [--device NAME]

Needs the game's files (read only), and a Vulkan driver. It cooks DecalBlocks with kiln-vfxcook, runs kiln_decal (on the CPU, spvsim) to write each
decal's record as a client's GPU would, fills the material table and the bindless textures the way the game's loader does, and dispatches the game's
DeferredLighting over a made-up G-buffer seen from straight above. A surface flagged unlit leaves the shader right after its decal loop, with the blended
emissive as its colour: with a white emissive map and tint patched into the record (Kiln's are 0), each pixel reads the decal's weight there. So the numbers
below are what the game's shader made of Kiln's record, material and textures: where the image lies and which way up, the surfaces it takes, the slope, the
depth, the fade, and which of two decals is on top.

What this can't show: the game's loader accepting the material, its clusters, the VFX system running the module, its lighting of the decal's albedo and
normal, or how it looks in the world. Exit code 0 means every check held.
"""
import argparse
import ctypes
import json
import math
import os
import struct
import subprocess
import sys
import tempfile
import zlib
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
ROOT = HERE.parents[2]
SHADERS = ROOT / "native" / "services" / "vfx" / "shaders"
sys.path.insert(0, str(SHADERS / "test"))

ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
ap.add_argument("--device", default="NVIDIA")
args = ap.parse_args()

KILN_OUT = Path(os.environ.get("KILN_OUT", Path(tempfile.gettempdir()) / "kiln-vfx-gpu"))
subprocess.run([str(SHADERS / "gpu" / "build.sh")], check=True, capture_output=True, env={**os.environ, "KILN_OUT": str(KILN_OUT)})

import gpu  # noqa: E402
from test_vfxcook import Mod, cook  # noqa: E402
from harness import DECALS, P, Entry, World  # noqa: E402
from spvsim import Sim  # noqa: E402
from kfc import vfx as checks  # noqa: E402

SIZE = 64                  # pixels each way; the shader's groups are 8x8
FORMATS = {"BC7_srgb_block": 146, "BC5_unorm_block": 141}
R32F, RGBA32F, RGBA8UI, R32UI, RGBA8 = 100, 109, 41, 98, 37
STATIC, CHARACTER = 8, 0x10   # RenderInstanceData.decalLayerMask: a model without a skeleton, one with


def png(w, h, fn):
    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
    rows = b"".join(b"\0" + b"".join(bytes(fn(x, y)) for x in range(w)) for y in range(h))
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b"")


# one alpha per quarter of the image, so its orientation shows: top left 1, top right 2/3, bottom left 1/3, bottom right nothing
ALPHA = {(0, 0): 255, (1, 0): 170, (0, 1): 85, (1, 1): 0}
ART = png(64, 64, lambda x, y: (255, 255, 255, ALPHA[x // 32, y // 32]))
BLOCKS = {
    # flattenGrass 0: this checks the lighting, which reads no scatter map
    "x": {"decals": [{"texture": "q.png", "size": 2, "lifetime": 10, "fadeOut": 5, "flattenGrass": 0}]},
    "y": {"decals": [{"texture": "q.png", "size": 2, "surfaces": ["characters"], "flattenGrass": 0}]},
}

failures = 0


def check(what, got, want, tol=3 / 255):
    global failures
    ok = all(abs(g - w) <= tol for g, w in zip(got, want))
    print(f"{'PASS' if ok else 'FAIL'} {what}: {[round(g, 3) for g in got]} (want {[round(w, 3) for w in want]}, within {tol:.3f})", flush=True)
    failures += not ok


tmp = tempfile.TemporaryDirectory()
cooked = cook(Mod(tmp.name, "gpu-test", BLOCKS, files={"q.png": ART}), tmp=tmp.name)
assert not cooked.report["errors"], cooked.report["errors"]

dev = gpu.Gpu(args.device)
lib = dev.lib
lib.vg_image_bc.argtypes = [ctypes.c_uint32, ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_char_p, ctypes.c_uint64]
lib.vg_image.argtypes = [ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32, ctypes.c_int, ctypes.c_char_p]
gpc = gpu.GpcLayouts()
RENDERER = "renderer/renderer.gpc"
pipeline_info = next(p for p in gpc.gpc[RENDERER]["computePipelines"] if p["name"] == "DeferredLighting")
layout_name = gpc.gpc[RENDERER]["pipelineLayouts"][pipeline_info["pipelineLayoutIndex"]]["debugName"]
layout, names, _, _ = gpc.build(dev, RENDERER, layout_name, 0)
entry_point = pipeline_info["computeShader"]["entryPoint"]
pipe = dev.compute(layout, gpc.module(RENDERER, pipeline_info["computeShader"]), entry=entry_point.encode(), label="DeferredLighting")


def buffer(name, size):
    i, view = dev.buffer(size)
    view[:] = bytes(size)
    dev.ok(lib.vg_bind_buffer(layout, names[name][0], names[name][1], i), name)
    return view


def image(name, fmt, stride, pixels, kind=0):
    i = dev.ok(lib.vg_image(SIZE, SIZE, 1, fmt, stride, kind, pixels), name)
    dev.ok(lib.vg_bind_image(layout, names[name][0], names[name][1], 0, i), name)
    return i


constants = buffer("g_constants", 2048)
struct.pack_into("<II2f", constants, 32, SIZE, SIZE, 1 / SIZE, 1 / SIZE)      # resolution and its inverse
# inverse view-projection rows: the screen looks straight down, +x right and +z up, 4 m across; height = depth - 0.5
struct.pack_into("<16f", constants, 176, 2, 0, 0, 0, 0, 0, 1, -0.5, 0, 2, 0, 0, 0, 0, 0, 1)
struct.pack_into("<I", constants, 300, 1)                                     # one decal
cluster = buffer("g_clusterCullingInfo", 64)
struct.pack_into("<3I", cluster, 0, 1, 1, 1)                                  # one cell
struct.pack_into("<I", cluster, 32, 128)                                      # bytes of decal bits per cell
struct.pack_into("<4f", cluster, 48, 1 / SIZE, 1 / SIZE, 1, 1)
buffer("g_decalCellData", 16)                                                 # decals 0..0 in the cell
struct.pack_into("<I", buffer("g_clusterCullingVisibleDecalBits", 128), 0, 1)
records = buffer("g_decalData", 224)                                          # room for two
materials = buffer("g_decalMaterialData", 80)                                 # material 1: 0 is "not loaded"
buffer("g_textureFeedbackBuffer", 4096)
buffer("g_textureFeedbackConstants", 256)
colour = image("g_sceneColor", RGBA32F, 16, None, kind=5)

BINDLESS = 4
next_texture = 1


def bindless(texture):
    global next_texture
    dev.ok(lib.vg_bind_image(layout, BINDLESS, 0, next_texture, texture), "bindless")
    next_texture += 1
    return next_texture - 1


white = bindless(dev.ok(lib.vg_image(4, 4, 1, RGBA8, 4, 0, b"\xff" * 64), "white"))


def load(name):
    """A block's cooked decal: its KD_* block, and its material's 40 bytes with the texture indices patched in as the loader does."""
    v = cooked.decoded(cooked.blocks()[name]["guid"], "keen::VfxResource")
    entry = next(p for p in v["particles"] if p["stateSizeInBytes"] == P["KD_STATE_SIZE"])
    r = entry["evaluateParametersGpuResourceDataRange"]
    block = bytearray(checks.resource_data(v)[r["start"]:r["start"] + P["KD_BLOCK_SIZE"]])
    struct.pack_into("<I", block, P["KD_MATERIAL"], 1)                        # as the loader patches it
    d = cooked.decoded(v["decals"][0]["decal"], "keen::RenderDecal")["dataBlock"]
    data = bytearray(d["data"]) if isinstance(d["data"], list) else bytearray.fromhex(d["data"]["bytes"])
    textures = []
    for t in d["textures"]:
        x = t["texture"]
        chain = cooked.blob(x["content"]["hash"])
        textures.append(bindless(dev.ok(lib.vg_image_bc(x["width"], x["height"], FORMATS[x["format"]], x["levelCount"], 16, chain, len(chain)), x["debugName"])))
    for point in d["patchPoints"]:
        if point["type"] == "Texture":
            struct.pack_into("<I", data, point["offset"], textures[point["parameterIndex"]])
    struct.pack_into("<I", data, 0x10, white)                                 # test only: an emissive map
    return bytes(block), bytes(data)


DECAL = Sim((SHADERS / "build" / "kiln_decal.spv").read_bytes())


def record(block, age=0.0, tint=(1.0, 1.0, 1.0, 1.0)):
    w = World([Entry(DECAL, depth=0, state_size=P["KD_STATE_SIZE"], params=block)], position=(0.0, 0.0, 0.0))
    w.set_play(age=age)
    w.tick()
    w.check()
    b = w.buf[DECALS]
    assert w.counter(w.draw_counters["decal"]) == 1 and b.u32(0x60) == 1, "kiln_decal wrote no record"
    out = bytearray(struct.pack("<28I", *(b.u32(4 * k) for k in range(28))))
    struct.pack_into("<4f", out, 0x50, *tint)                                 # test only: the emissive tint
    return bytes(out)


def surface(mask=STATIC, tilt=0.0, depth=0.5, own=0):
    """An unlit surface all over the screen: its decal mask, its normal tilted from up towards +x, its depth (height = depth - 0.5) and its own
    emissive (RGB9E5)."""
    s, c = math.sin(math.radians(tilt)), math.cos(math.radians(tilt))
    a, b = s / (s + c), c / (s + c)                                          # the G-buffer's octahedral normal
    image("g_sceneDepth", R32F, 4, struct.pack("<f", depth) * SIZE ** 2)
    image("g_gbuffer0", RGBA32F, 16, struct.pack("<4f", 0.5, 0.5, 0.5, 1) * SIZE ** 2)
    image("g_gbuffer1", RGBA32F, 16, struct.pack("<4f", (a + b + 1) / 2, (b - a + 1) / 2, 0.5, 1) * SIZE ** 2)
    image("g_gbuffer2", RGBA8UI, 4, struct.pack("<4B", 0, 0, 0, 1) * SIZE ** 2)   # w bit 0: unlit
    image("g_gbuffer3", R32UI, 4, struct.pack("<I", own) * SIZE ** 2)
    image("g_visibilityBufferA", R32UI, 4, struct.pack("<I", 1 << 27 | mask) * SIZE ** 2)


# pixel centres of the image's four quarters (top left, top right, bottom left, bottom right) and of two pixels beside the decal
QUARTERS = [(24, 24), (40, 24), (24, 40), (40, 40)]
BESIDE = [(4, 4), (60, 32)]
WANT = [ALPHA[q] / 255 for q in ((0, 0), (1, 0), (0, 1), (1, 1))]


def shade(rec, material, channel=0):
    records[:len(rec)] = rec
    materials[40:80] = material
    dev.begin()
    lib.vg_cmd_bind_compute(pipe, layout)
    lib.vg_cmd_dispatch(SIZE // 8, SIZE // 8, 1)
    dev.submit()
    out = (ctypes.c_uint8 * (SIZE * SIZE * 16))()
    dev.ok(lib.vg_read_image(colour, out), "read")
    raw = bytes(out)
    return [struct.unpack_from("<f", raw, 16 * (y * SIZE + x) + 4 * channel)[0] for x, y in QUARTERS + BESIDE]


x_block, x_material = load("x")
y_block, y_material = load("y")
x = record(x_block)

surface(mask=0, own=1 | 1 << 9 | 1 << 18 | 22 << 27)                            # a surface that takes no decals, glowing 0.25
check("the surface's own emissive comes out of the unlit exit", shade(x, x_material), [0.25] * 6)
surface()
check("on the ground: the image's top along +z, its right along +x, its alpha the weight", shade(x, x_material), WANT + [0, 0])
surface(mask=CHARACTER)
check("a character: left alone by default", shade(x, x_material), [0] * 6)
check("a character, with Surfaces of characters", shade(record(y_block), y_material), WANT + [0, 0])
surface()
check("the ground, with Surfaces of characters", shade(record(y_block), y_material), [0] * 6)


def slope_weight(tilt, max_slope=66):
    """The game's smoothstep over the slope: nothing from MaxSlope on (normalFade is 0.1 above the value there), whole 0.2 of it before."""
    gone = math.cos(math.radians(max_slope)) * 0.5 + 0.5
    s = min(max((math.cos(math.radians(tilt)) * 0.5 + 0.5 - gone) / 0.2, 0.0), 1.0)
    return s * s * (3 - 2 * s)


surface(tilt=30)
check("a 30 degree slope, under MaxSlope 66: whole", shade(x, x_material), WANT + [0, 0])
surface(tilt=45)
check("a 45 degree slope: thinning out on the way to MaxSlope", shade(x, x_material), [w * slope_weight(45) for w in WANT] + [0, 0])
surface(tilt=67)
check("a 67 degree slope, just past MaxSlope 66", shade(x, x_material), [0] * 6)
surface(depth=1.4)
edge = 1 - 0.9 ** 8
check("0.9 of the depth above the plane: faded by 1 - 0.9^8", shade(x, x_material), [w * edge for w in WANT] + [0, 0])
surface(depth=1.6)
check("past the depth", shade(x, x_material), [0] * 6)
surface()
check("half way through its fade out (age 7.5 of 10, fadeOut 5)", shade(record(x_block, age=7.5), x_material), [w / 2 for w in WANT] + [0, 0])

# two decals of one image in one place, the older first, as the sort leaves them: red for it, green for the newer
both = record(x_block, age=1.0, tint=(1, 0, 0, 1)) + record(x_block, tint=(0, 1, 0, 1))
struct.pack_into("<I", constants, 300, 2)
struct.pack_into("<I", buffer("g_decalCellData", 16), 0, 1 << 16)             # decals 0..1 in the cell
struct.pack_into("<I", buffer("g_clusterCullingVisibleDecalBits", 128), 0, 3)
surface()
check("two decals, the later in the list on top: it keeps its whole weight", shade(both, x_material, 1), WANT + [0, 0])
check("and the earlier only what the later leaves", shade(both, x_material, 0), [w * (1 - w) for w in WANT] + [0, 0])

print(f"{'all checks held' if failures == 0 else str(failures) + ' checks failed'} on {dev.info}", flush=True)
lib.vg_shutdown()
sys.exit(1 if failures else 0)
