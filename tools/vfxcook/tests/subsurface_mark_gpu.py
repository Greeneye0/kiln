#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Compare all six model targets on a Vulkan device, using the installed game's fragment shaders.

Set KILN_GAME (read only) and KILN_OUT. As in material_gpu.py, a small vertex shader supplies the
inputs to the game's fragment shader. Draw one tile per material with all 32 strength codes across
the columns. Inside each tile the 16 columns sample the centers of different BC4 blocks.
"""
import argparse
from collections import Counter
import ctypes as C
from pathlib import Path
import struct
import subprocess
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "native/services/ui/tests"))
import subsurface_mark_game_test as test  # noqa: E402

SAMPLES = (0, 1, 4, 8, 12, 16, 24, 31, 32, 35, 36, 48, 85, 127, 192, 255)
COLS, ROWS, TILE = 32, 16, len(SAMPLES)
W, H = COLS * TILE, ROWS * TILE
# sRGB, packed normal, material bytes, RGB9E5 word, velocity, highlight
TARGETS = ((43, 4), (64, 4), (41, 4), (98, 4), (78, 4), (9, 1))
D32 = 126
FLAG = 1 << 31
CASES = ("solid", "map", "brushed", "legacy", "emissive", "contact", "foliage", "highlight")


def vertex(debug):
    # Variant 1 has another flat uint before the position.
    fields = (["flat out uint"] * (1 + debug)
              + ["out vec3", "out vec3", "out vec4", "out vec4", "out vec2", "out vec4", "out vec2", "out vec3", "out float"])
    names = ["draw"] + (["debugId"] if debug else []) + ["pos", "normal", "tangent", "color", "uv", "bindPos", "n", "prev", "other"]
    src = "#version 450\n"
    for i, (field, name) in enumerate(zip(fields, names)):
        src += f"layout(location={i}) {field} {name};\n"
    src += "void main() {\n" + ("    debugId = 0u;\n" if debug else "")
    src += f"    const ivec2 grid = ivec2({COLS}, {ROWS});\n"
    src += """
    int i = gl_InstanceIndex;
    draw = uint(i);
    uv = vec2(gl_VertexIndex & 1, gl_VertexIndex >> 1);
    vec2 p = (vec2(i % grid.x, i / grid.x) + uv) / vec2(grid);
    gl_Position = vec4(p * 2.0 - 1.0, 0.5, 1.0);
    pos = vec3(p, -2.0);
    normal = vec3(0.0, 0.0, 1.0);
    tangent = vec4(1.0, 0.0, 0.0, 1.0);
    color = vec4(1.0);
    bindPos = vec4(0.0);
    n = vec2(0.0);
    prev = vec3(p - 0.5, 1.0);
    other = 0.0;
}
"""
    return subprocess.run(["glslc", "--target-env=vulkan1.2", "-fshader-stage=vertex", "-", "-o", "-"],
                          input=src.encode(), stdout=subprocess.PIPE, check=True).stdout


def scene(dev, gpc):
    vk = dev.lib
    intp = C.POINTER(C.c_int)
    vk.vg_graphics_pipeline.argtypes = [C.c_int, C.c_char_p, C.c_size_t, C.c_char_p, C.c_char_p, C.c_size_t, C.c_char_p,
                                        C.c_int, intp, intp, *([C.c_int] * 5), C.POINTER(C.c_double)]
    vk.vg_image.argtypes = [C.c_uint32] * 6 + [C.c_char_p]
    vk.vg_image_bc.argtypes = [C.c_uint32] * 5 + [C.c_char_p, C.c_uint64]
    vk.vg_cmd_render.argtypes = [C.c_int, intp, *([C.c_int] * 7), C.POINTER(C.c_float)]
    layout, names, _, _ = gpc.build(dev, test.RENDERER, "PbrModelRfxGBufferPipelineLayout", 0)

    def buffer(size, name):
        i, view = dev.buffer(size)
        dev.ok(vk.vg_bind_buffer(layout, *names[name][:2], i), name)
        return view

    buffer(256, "g_textureFeedbackConstants")
    buffer(1 << 16, "g_textureFeedbackBuffer")
    constants = buffer(2048, "g_constants")
    struct.pack_into("<f", constants, 0x240 + 20, 1.0)  # exposure for glow
    materials = buffer(244 * COLS * ROWS, "g_rfxMaterials")
    draws = buffer(80 * COLS * ROWS, "g_meshDrawData")
    instances = buffer(128 * COLS * ROWS, "g_instanceData")
    # Instanced and Meshlet use different bindings for the same pair of indices.
    culled_id, culled = dev.buffer(8 * COLS * ROWS)
    for binding in (5, 6):
        dev.ok(vk.vg_bind_buffer(layout, 2, binding, culled_id), "culled indices")
    for i in range(COLS * ROWS):
        struct.pack_into("<II", culled, i * 8, i, i)
        struct.pack_into("<I", draws, i * 80 + 12, i)
        glow = i // COLS >= ROWS // 2
        highlight = int(CASES[i // COLS % len(CASES)] == "highlight")
        struct.pack_into("<I", instances, i * 128 + 32, 0xffffffff)
        struct.pack_into("<II", instances, i * 128 + 40, highlight | (0xff8800 if glow else 0), 0xffffff00 | (128 if glow else 0))
        struct.pack_into("<I", instances, i * 128 + 68, 255)

    def bind(slot, image):
        dev.ok(vk.vg_bind_image(layout, 4, 0, slot, dev.ok(image, "texture")), "bindless")

    # Albedo, normal and material parameters vary inside every tile.
    for slot, pixel in enumerate((lambda x, y: (50 + 9*x, 40 + 11*y, 100, 255),
                                  lambda x, y: (90 + 5*x, 90 + 5*y, 255, 255),
                                  lambda x, y: (15*x, 15*y, 200, 255)), 1):
        data = bytes(c for y in range(TILE) for x in range(TILE) for c in pixel(x, y))
        bind(slot, vk.vg_image(TILE, TILE, 1, 37, 4, 0, data))
    data = b"".join(bytes([v, v]) + bytes(6) for v in SAMPLES)
    bind(4, vk.vg_image_bc(TILE * 4, 4, 139, 1, 8, data, len(data)))  # BC4_UNORM

    ib, index = dev.buffer(12)
    struct.pack_into("<6H", index, 0, 0, 1, 2, 2, 1, 3)
    cmd, indirect = dev.buffer(20)
    struct.pack_into("<5I", indirect, 0, 6, COLS * ROWS, 0, 0, 0)
    colors = (C.c_int * 6)(*[dev.ok(vk.vg_image(W, H, 1, fmt, b, 1, None), "target") for fmt, b in TARGETS])
    depth = dev.ok(vk.vg_image(W, H, 1, D32, 4, 2, None), "depth")

    def pipeline(vs, fs):
        formats = (C.c_int * 6)(*[fmt for fmt, _ in TARGETS])
        return dev.ok(vk.vg_graphics_pipeline(layout, vs, len(vs), b"main", fs, len(fs), b"fs_main",
                                              6, formats, (C.c_int * 30)(), D32, 7, 0, 0, 0, None), "model pipeline")

    def render(pipe):
        dev.begin()
        dev.ok(vk.vg_cmd_render(6, colors, depth, pipe, layout, ib, cmd, 1, 20, (C.c_float * 4)()), "render")
        dev.submit()
        pixels = []
        for image, (_, stride) in zip(colors, TARGETS):
            out = (C.c_ubyte * (W * H * stride))()
            dev.ok(vk.vg_read_image(image, out), "read")
            pixels.append(bytes(out))
        return pixels

    return materials, pipeline, render


def fill(materials, flag):
    inputs = []
    for i in range(ROWS * COLS):
        row, strength = divmod(i, COLS)
        case = CASES[row % len(CASES)]
        mapped = case in ("map", "contact", "brushed", "emissive")
        radius = (strength * 7 + row) % 32
        color = (i * 7919 + 13) & 0x7fff
        bits = 0x3e000000 | color | strength << 15 | radius << 20 | int(mapped) << 31
        flags = flag | {"brushed": 64, "legacy": 8192, "contact": 32, "foliage": 16384}.get(case, 0)
        t = 1/1024 if mapped else (strength + 1)/32
        if case == "solid":
            t = 0.0
        block = bytearray(244)
        for offset, handle in [(0x14, 1), (0x1c, 2), (0x2c, 3), (0x24, int(case == "emissive")), (0xa4, 4 if mapped else 0)]:
            struct.pack_into("<I", block, offset, handle)
        struct.pack_into("<ff", block, 0x3c, 1, 1)
        struct.pack_into("<f", block, 0x5c, (strength + 1)/32)
        struct.pack_into("<I", block, 0x8c, bits)
        struct.pack_into("<IIIf", block, 0x94, 255, 255, 255, t)
        struct.pack_into("<f", block, 0xa8, 2.0)
        struct.pack_into("<I", block, 0xf0, flags)
        materials[i*244:(i+1)*244] = block
        inputs.append([(flags, bits, t * v/255 if mapped else t) for v in SAMPLES])
    return inputs


def compare(lib, base, marked, inputs, flag, glow):
    for k in (range(6) if not flag else (0, 1, 4, 5)):
        assert base[k] == marked[k], f"changed target {k}, flag={flag}, glow={glow}"
    if not flag:
        return Counter(unflagged=W*H)

    counts = Counter()
    b, g = (memoryview(base[k]).cast("I") for k in (2, 3))
    m, w = (memoryview(marked[k]).cast("I") for k in (2, 3))
    for i in range(W * H):
        y, x = divmod(i, W)
        row = y // TILE
        case = CASES[row % len(CASES)]
        args = inputs[row * COLS + x // TILE][x % TILE]
        want = lib.reference(*args, b[i], g[i])
        got = w[i] << 32 | m[i]
        assert got == want, f"{x},{y} {case} glow={glow} {args}: {got:016x} != {want:016x}, game {g[i]:08x}{b[i]:08x}"
        assert not b[i] & FLAG
        if case == "brushed":
            assert b[i] >> 24 & 2
        elif case == "legacy":
            assert b[i] >> 24 & 32
        elif case == "emissive" or (glow and row >= ROWS // 2):
            assert g[i] != 0, f"expected glow at {x},{y}"
        counts["marked" if m[i] & FLAG else "kept"] += 1
    assert counts["marked"] and counts["kept"]
    return counts


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--device", default="NVIDIA")
    gpu, gpc, lib = test.setup()
    subprocess.run([ROOT / "native/services/vfx/shaders/gpu/build.sh"], check=True)
    dev = gpu.Gpu(parser.parse_args().device)
    try:
        materials, pipeline, render = scene(dev, gpc)
        vertexes = [vertex(i) for i in range(2)]
        totals = Counter()
        for name, variant, original in test.models(gpc):
            print(name, variant, flush=True)
            counts = Counter()
            for glow in (False, True):
                code = test.rewrite(lib, original, glow=True) if glow else original
                marked = test.rewrite(lib, code)
                test.validate(marked)
                before, after = (pipeline(vertexes[variant], shader) for shader in (code, marked))
                for flag in (0, FLAG):
                    inputs = fill(materials, flag)
                    counts.update(compare(lib, render(before), render(after), inputs, flag, glow))
            print(dict(counts), flush=True)
            totals.update(counts)
        assert totals["unflagged"] == 8 * W * H == totals["marked"] + totals["kept"]
        print("PASS six targets,", sum(totals.values()), "pixel comparisons", dict(totals))
    finally:
        dev.lib.vg_shutdown()


if __name__ == "__main__":
    main()
