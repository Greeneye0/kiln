#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The whole-character overlay on a real GPU: the installed game's own model G-buffer fragment shaders with Kiln's glow
patch and overlay block linked in (overlay_patch_cli), drawn headless. No game runs.

  KILN_GAME=<game folder> KILN_OUT=<dir> python3 -I native/services/ui/tests/overlay_gpu_test.py [--device NAME]

For every shader: an unmarked instance draws the game's picture byte for byte in all six targets, a glow without an
overlay draws the shipped glow's, and a marked one shows its layer. On the first also: strength, spread, stain,
roughness, 23 layers over chained rows, and glow with an overlay. It reuses the harness of
tools/vfxcook/tests/material_gpu.py (read only), with its sampler repeating as the game's does.
Skipped (exit 0) when KILN_GAME is unset or has no game, or glslc is missing. Never writes under KILN_GAME.

What it can't show: the projection on real armour (the vertex shader is the test's own), the live binding and the
instance marking."""
import hashlib
import os
import re
import shutil
import struct
import subprocess
import sys
from pathlib import Path

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
UI = HERE.parent
ROOT = HERE.parents[3]
sys.path.insert(0, str(HERE))
import fog_patch_tools as T  # noqa: E402

FIRST = 26632  # a bindless slot no range of the game owns
LAYER_COLOR = (180, 20, 10)


def shaders(G, out):
    """[(name, variant, the game's, its glow copy, glow copy with the overlay)] for every distinct module the glow patch
    accepts."""
    exe = out / "overlay_patch_cli"
    subprocess.run(["g++", "-std=c++20", "-O1", "-Wall", "-Wextra", "-Werror", "-I", str(UI), str(HERE / "overlay_patch_cli.cpp"),
                    str(UI / "overlay_patch.cpp"), str(UI / "mesh_glow_patch.cpp"), "-o", str(exe)], check=True)
    mods, linked = out / "modules", out / "linked"
    for d in (mods, linked):
        shutil.rmtree(d, ignore_errors=True)
        d.mkdir()
    L = G.GpcLayouts()
    labels = {}
    for name in sorted(L.gpc):
        blob = L.code_blob(name)
        for label, start, count in T.modules_of(L.gpc[name]):
            code = blob[start:start + count]
            path = mods / f"{hashlib.sha1(code).hexdigest()}.spv"
            if str(path) not in labels:
                path.write_bytes(code)
            labels.setdefault(str(path), []).append(label)
    listfile = out / "list.txt"
    listfile.write_text("".join(f"{p}\n" for p in sorted(labels)))
    r = subprocess.run([str(exe), str(linked), str(listfile)], capture_output=True, text=True, check=True)
    found = []
    for line in r.stdout.splitlines():
        path, plain, both = line.split("\t")
        label = sorted(labels[path])[0]
        if both != "linked":
            sys.exit(f"FAIL {label}: the overlay does not link into the glow copy: {both}")
        base = linked / Path(path).name
        found.append((label, int(label.rsplit(":v", 1)[1]), Path(path).read_bytes(),
                      Path(f"{base}.glow.spv").read_bytes(), Path(f"{base}.glow_linked.spv").read_bytes()))
    shutil.rmtree(mods, ignore_errors=True)  # the game's modules are not kept
    shutil.rmtree(linked, ignore_errors=True)
    return found


def harness(out, device):
    """tools/vfxcook/tests/material_gpu.py up to its runs, as a namespace; its helper built with a repeating sampler."""
    path = ROOT / "tools/vfxcook/tests/material_gpu.py"
    source = path.read_text().split("\nrun_gbuffer()\nrun_visibility()")[0]
    build = 'subprocess.run([str(SHADERS / "gpu" / "build.sh")], check=True, capture_output=True, env={**os.environ, "KILN_OUT": str(KILN_OUT)})'
    if source.count(build) != 1:
        sys.exit("FAIL material_gpu.py no longer builds its helper the way this test expects")
    source = source.replace(build, '''gs = (SHADERS / "gpu" / "vfxgpu.cpp").read_text()
KILN_OUT.mkdir(parents=True, exist_ok=True)
(KILN_OUT / "vfxgpu_wrap.cpp").write_text(gs.replace("ADDRESS_MODE_CLAMP_TO_EDGE", "ADDRESS_MODE_REPEAT"))
subprocess.run(["g++", "-std=c++17", "-O1", "-fPIC", "-shared", "-I", str(ROOT / "native/third_party/imgui/vulkan-headers/include"),
                "-I", str(SHADERS / "gpu"), str(KILN_OUT / "vfxgpu_wrap.cpp"), "-o", str(KILN_OUT / "libvfxgpu.so"), "-lvulkan"], check=True)''')
    os.environ["KILN_OUT"] = str(out)
    sys.modules.pop("gpu", None)  # gpu.py fixes its folder when imported; the harness imports it again, with this one
    sys.argv = [str(path), "--device", device]
    H = {"__file__": str(path), "__name__": "material_gpu"}
    exec(compile(source, str(path), "exec"), H)
    return H


def main():
    device = sys.argv[sys.argv.index("--device") + 1] if "--device" in sys.argv else "NVIDIA"
    if not os.environ.get("KILN_GAME"):
        print("SKIP overlay_gpu_test: KILN_GAME names no game folder")
        return 0
    if not shutil.which("glslc"):
        print("SKIP overlay_gpu_test: glslc is not installed")
        return 0
    out = T.out_dir("overlay-gpu-test")
    G = T.import_gpu()
    if not G.have_game():
        print(f"SKIP overlay_gpu_test: no enshrouded.kfc in {os.environ['KILN_GAME']}")
        return 0
    found = shaders(G, out)
    if not found:
        sys.exit("FAIL the glow patch accepts no shader of this game build")
    H = harness(out, device)
    import numpy as np

    lib, dev, chk, gbuffer, size = H["lib"], H["dev"], H["check"], H["GBUFFER"], H["SIZE"]
    layout, names, _, _ = H["gpc"].build(dev, H["renderer"], "PbrModelRfxGBufferPipelineLayout", 0)
    buffers = H["world"](layout, names)
    bound = H["Bound"](layout, 4, buffers)
    instance = buffers["g_instanceData"]
    flat_vs = H["VS_GBUFFER"].replace("o6 = vec4(0.0);", "o6 = vec4(uv, 0.0, 0.0);").replace("o7 = vec2(0.0);", "o7 = vec2(0.0, 1.0);")
    # variant 1 has one more flat input in front, so every location moves up by one
    shifted_vs = re.sub(r"location = (\d+)", lambda m: f"location = {int(m[1]) + 1}", flat_vs)
    shifted_vs = shifted_vs.replace("layout(location = 1) flat out uint o0;",
                                    "layout(location = 0) flat out uint o00;\nlayout(location = 1) flat out uint o0;")
    shifted_vs = shifted_vs.replace("o0 = 0u;", "o0 = 0u; o00 = 0u;")
    vertex = [H["glsl"](flat_vs, "overlay_flat"), H["glsl"](shifted_vs, "overlay_flat1")]
    colors, depth = H["targets_of"](gbuffer), dev.ok(lib.vg_image(size, size, 1, H["VK"]["D32_sfloat"], 4, 2, None), "depth")

    def texture(slot, array, fmt=43):
        height, width = array.shape[:2]
        data = array.tobytes()
        image = dev.ok(lib.vg_image(width, height, 1, fmt, len(data) // (width * height), 0, data), "texture")
        dev.ok(lib.vg_bind_image(layout, 4, 0, slot, image), "bindless")

    def plain(r, g, b, a):
        return np.full((4, 4, 4), (r, g, b, a), np.uint8)

    texture(FIRST + 1, plain(*LAYER_COLOR, 255))
    ramp = np.zeros((4, 256, 4), np.uint8)
    ramp[..., :3] = 255
    ramp[..., 3] = np.arange(256)
    texture(FIRST + 2, ramp)
    texture(FIRST + 3, plain(255, 255, 255, 0))
    cycle = [(255, 0, 0), (0, 255, 0), (0, 0, 255)]
    for i, c in enumerate(cycle):
        texture(FIRST + 10 + i, plain(*c, 255))

    def table(rows):
        """rows: {row: (layers in the chain, next row, [layer texels])}, as overlay_table.h writes them."""
        t = np.zeros((256, 32, 4), np.float32)
        for r, (total, nxt, layers) in rows.items():
            t[r, 0] = (total, nxt, 0, 0)
            for i, texels in enumerate(layers):
                t[r, 1 + 3 * i:4 + 3 * i] = np.array(texels, np.float32).reshape(3, 4)
        texture(FIRST, t, 109)

    def layer(slot, strength, k=1.0, soft=0.2, cover=1.0, rough=0.2, spread=1.0):
        return (slot, strength, k, soft, 1.0, 1.0, 1.0, 1.0, cover, rough, spread, 0)

    def mark(on=True, row=0, glow=0, rgb=1, garbage=0):
        """The instance words: glow bits, then the table slot and row in the tint's top bytes."""
        struct.pack_into("<I", instance, 0x28, (rgb << 8) if (on or glow) else 0)
        struct.pack_into("<I", instance, 0x2c, 0xffffff00 | glow << 1)
        tint = [0xffffff | garbage << 24] * 3
        if on:
            tint = [0xffffff | (FIRST & 0xff) << 24, 0xffffff | (0x80 | FIRST >> 8) << 24, 0xffffff | row << 24]
        struct.pack_into("<3I", instance, 0x60, *tint)

    def glow_only():
        mark(False, glow=90, rgb=0xF800)
        instance[0x63] = instance[0x67] = instance[0x6b] = 0

    failed = []

    def same(what, a, b, only=range(6)):
        bad = [i for i in only if a[i] != b[i]]
        print(f"{'FAIL' if bad else 'PASS'} {what}{': differs in outputs ' + str(bad) if bad else ''}", flush=True)
        if bad:
            failed.append(what)

    def texel(g, x, y):
        n = struct.unpack("<I", H["pixel"](g[1], x, y))[0]
        albedo, material = H["pixel"](g[0], x, y), H["pixel"](g[2], x, y)
        return dict(albedo=tuple(albedo[:3]), ao=albedo[3], normal=n & 0xfffff, rough=(n >> 20 & 1023) / 1023,
                    metal=material[0], rest=tuple(material[1:]))

    def to_srgb(v):
        return 255 * (12.92 * v if v <= 0.0031308 else 1.055 * v ** (1 / 2.4) - 0.055)

    for label, variant, game, glow, both in found:
        pipes = {k: H["pipeline"](layout, vertex[variant], code, gbuffer) for k, code in (("game", game), ("glow", glow), ("both", both))}

        def shot(which):
            H["draw"](pipes[which], layout, colors, depth)
            return [H["read"](t, b) for t, (_, b) in zip(colors, gbuffer)]

        table({0: (1, 0, [layer(FIRST + 1, 1.0)])})
        for material in H["MATERIALS"]:
            bound.select(material)
            for garbage in (0, 0x7f, 0xff):
                mark(False, garbage=garbage)
                reference = shot("game")
                same(f"{label}, {material}, unused, colour top bytes {garbage:#x}: the game's picture", shot("both"), reference)
            glow_only()
            same(f"{label}, {material}, glow only: the shipped glow", shot("both"), shot("glow"))
        bound.select("solid")
        mark()
        chk(f"{label}: strength 1 shows the layer", texel(shot("both"), 40, 40)["albedo"], LAYER_COLOR, 1)
        if label != found[0][0]:
            continue
        mark(False)
        base = shot("game")
        b0 = texel(base, 40, 40)
        table({0: (1, 0, [layer(FIRST + 1, 0.0)])})
        mark()
        same("strength 0: the game's picture", shot("both"), base)
        table({0: (1, 0, [layer(FIRST + 1, 1.0)])})
        g = shot("both")
        v = texel(g, 40, 40)
        chk("strength 1, cover: roughness is the layer's", v["rough"], 0.2, 0.002)
        chk("strength 1, cover: metal gone", v["metal"], 0, 0)
        same("strength 1: emissive, motion, highlight untouched", g, base, (3, 4, 5))
        chk("strength 1: AO and normal kept", (v["ao"], v["normal"]), (b0["ao"], b0["normal"]), 0)
        chk("strength 1: reflectance, translucency, flags kept", v["rest"], b0["rest"], 0)
        table({0: (1, 0, [layer(FIRST + 1, 1.0, cover=0.0)])})
        v = texel(shot("both"), 40, 40)
        stained = [to_srgb(H["to_linear"](a / 255) * H["to_linear"](c / 255)) for a, c in zip(b0["albedo"], LAYER_COLOR)]
        chk("strength 1, stain: the surface times the colour", v["albedo"], stained, 2)
        chk("stain keeps metal", v["metal"], b0["metal"], 0)
        table({0: (1, 0, [layer(FIRST + 1, 1.0, rough=-1)])})
        chk("roughness below 0: the surface keeps its own", texel(shot("both"), 40, 40)["rough"], b0["rough"], 0)
        for s in (0.25, 0.5, 0.75):
            table({0: (1, 0, [layer(FIRST + 2, s, soft=0.01)])})
            g = shot("both")
            covered = sum(texel(g, x, 128)["albedo"][0] > 250 for x in range(size)) / size
            chk(f"spread, alpha ramp, strength {s}: share covered", covered, s, 0.02)
        table({0: (1, 0, [layer(FIRST + 3, 1.0)])})
        chk("spread, mask alpha 0, strength 1: stays clean", texel(shot("both"), 40, 40)["albedo"], b0["albedo"], 1)
        many = [layer(FIRST + 10 + i % 3, 1.0) for i in range(23)]
        table({7: (23, 8, many[:10]), 8: (0, 9, many[10:20]), 9: (0, 0, many[20:])})
        mark(row=7)
        chk("23 layers over three rows: the last one wins", texel(shot("both"), 40, 40)["albedo"], cycle[22 % 3], 0)
        table({7: (22, 8, many[:10]), 8: (0, 9, many[10:20]), 9: (0, 0, many[20:])})
        chk("22 layers: the 22nd wins", texel(shot("both"), 40, 40)["albedo"], cycle[21 % 3], 0)
        table({0: (1, 0, [layer(FIRST + 1, 1.0)])})
        mark()
        only = shot("both")
        mark(glow=90, rgb=0xF800)
        together = shot("both")
        glow_only()
        alone = shot("both")
        same("glow and overlay together: the colour is the overlay's", together, only, (0, 1, 2))
        same("glow and overlay together: the emissive is the glow's", together, alone, (3, 4, 5))

    bad = len(failed) + H["failures"]
    print(f"overlay_gpu_test: {'FAILED (' + str(bad) + ')' if bad else f'OK ({len(found)} shaders)'} on {dev.info}")
    lib.vg_shutdown()
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
