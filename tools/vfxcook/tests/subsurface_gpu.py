#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Headless DeferredLighting, both variants, from KILN_GAME (read only).

Set KILN_OUT outside the checkout. Run with python3 -IB, numpy, a C++17 compiler
and Vulkan. No app, swapchain or game process. Use a separate output folder
per job. Supply --cli PATH to subsurface_lighting_cli and have spirv-val on PATH.

  controls     identity and deliberate shader error (no --cli needed)
  compare      unmarked equality across all outputs (default)
  reference    marked pixels against the independent calculation
  payloads     finite output for every word (use --variant 0 or 1 for shorter runs)
  noise        compare a sphere to 256 neighbours at --size
  time         median GPU timestamps at --size
  portraits    side, back and lamp lighting, plus highlight isolation (needs Pillow)

Use --validate for the Khronos synchronization layer, except when measuring time.
"""
import argparse
import ctypes
import ctypes.util
import hashlib
import math
import os
from pathlib import Path
import struct
import subprocess
import sys

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path[:0] = [str(HERE), str(ROOT / "native/services/vfx/shaders/test")]
GPC = "renderer/renderer.gpc"
# VkFormat, numpy dtype, channels. The three storage formats are part of the SPIR-V.
R32F, RGBA32F, RGBA8UI, R32UI = 100, 109, 41, 98
FORMATS = {R32F: ("<f4", 1), RGBA32F: ("<f4", 4), RGBA8UI: ("u1", 4), R32UI: ("<u4", 1),
           37: ("u1", 4), 9: ("u1", 1), 97: ("<f2", 4), 64: ("<u4", 1)}
OUTPUTS = {"sceneColor": (97, "<f2", 4), "sceneBrightness": (76, "<f2", 1), "bloomEmissiveMask": (9, "u1", 1)}


def skip(reason):
    print("SKIP", reason)
    raise SystemExit(0)


def device(args, out):
    if not ctypes.util.find_library("vulkan"):
        skip("no Vulkan loader")
    import gpu

    class OptionalGpu(gpu.Gpu):
        def fatal(self, what):
            if what.startswith("vg_init -2 "):
                skip(what)
            super().fatal(what)

    gpu.LIBRARY = "libsubsurface_gpu.so"
    subprocess.run([os.environ.get("CXX", "g++"), "-std=c++17", "-O1", "-shared", "-fPIC",
                    "-I", ROOT / "native/third_party/imgui/vulkan-headers/include", HERE / "subsurface_gpu.cpp",
                    "-lvulkan", "-o", out / gpu.LIBRARY], check=True)
    try:
        dev = OptionalGpu(args.device, int(args.validate))
    except SystemExit as e:
        if e.code == 4 and not args.validate:
            skip("Vulkan unavailable")
        raise
    dev.lib.vg_image.argtypes = [ctypes.c_uint32] * 6 + [ctypes.c_void_p]
    return dev


def wrong(code):
    """Negative control: double the Lambertian factor in the game's actual SPIR-V."""
    words = np.frombuffer(code, "<u4").copy()
    i, changed = 5, 0
    while i < len(words):
        n, op = divmod(int(words[i]), 65536)
        assert n and i + n <= len(words)
        if op == 43 and n == 4 and words.view("<f4")[i+3] == np.float32(1 / math.pi):  # OpConstant
            words.view("<f4")[i+3] *= 2
            changed += 1
        i += n
    assert changed, "negative control did not change the shader"
    return words.tobytes()


def patch(cli, code, variant, out):
    original, patched = (out / f"lighting-{variant}-{k}.spv" for k in ("game", "patched"))
    original.write_bytes(code)
    patched.unlink(missing_ok=True)
    subprocess.run([cli, original, patched], check=True)
    subprocess.run(["spirv-val", "--target-env", "vulkan1.3", "--scalar-block-layout", patched], check=True)
    result = patched.read_bytes()
    assert result != code, "patcher returned an unchanged shader"
    print(f"v{variant} patched sha256={hashlib.sha256(result).hexdigest()}")
    return result


class Renderer:
    def __init__(self, dev, args, out):
        import gpu
        self.dev = dev
        self.lib = dev.lib
        self.gpc = gpc = gpu.GpcLayouts()
        renderer = gpc.gpc[GPC]
        p = next(p for p in renderer["computePipelines"] if p["name"] == "DeferredLighting")
        name = renderer["pipelineLayouts"][p["pipelineLayoutIndex"]]["debugName"]
        self.layout, self.names, _, _ = gpc.build(dev, GPC, name, 0)
        shader, blob = p["computeShader"], gpc.code_blob(GPC)
        assert len(shader["variants"]) == 2
        self.pipes = {}
        for i, v in enumerate(shader["variants"]):
            if args.variant is not None and i != args.variant:
                continue
            r = v["strippedCode"]["range"]
            game = blob[r["start"]:r["start"] + r["count"]]
            print(f"v{i} game sha256={hashlib.sha256(game).hexdigest()}")
            other = wrong(game) if args.mode == "controls" else patch(args.cli, game, i, out)
            self.pipes[i] = tuple(dev.compute(self.layout, code, shader["entryPoint"].encode(), f"v{i}/{k}")
                                  for k, code in enumerate((game, other)))
        self.buffers, self.images, self.targets = {}, {}, {}
        self.feedback = self.buffer("textureFeedbackBuffer", 4096)
        self.buffer("textureFeedbackConstants", 256)
        self.c = self.buffer("constants", 2048)
        self.cluster = self.buffer("clusterCullingInfo", 64)
        struct.pack_into("<f", self.buffer("zoneVisualizationSdf", 16), 4, 1)
        self.size = None

    def binding(self, name):
        return self.names["g_" + name][:2]

    def buffer(self, name, n):
        if name not in self.buffers:
            i, buf = self.dev.buffer(n)
            self.dev.ok(self.lib.vg_bind_buffer(self.layout, *self.binding(name), i), name)
            self.buffers[name] = buf
        return self.buffers[name]

    def image(self, name, a, fmt=R32F):
        dtype, channels = FORMATS[fmt]
        a = np.ascontiguousarray(a, dtype=dtype)
        d, h, w = a.shape if a.ndim == 3 and channels == 1 else (1, *a.shape[:2])
        stride = a.itemsize * channels
        assert a.nbytes == d*h*w*stride
        if name in self.images:
            self.lib.skin_release(self.images[name])
        i = self.dev.ok(self.lib.vg_image(w, h, d, fmt, stride, 0, a.ctypes.data), str(name))
        self.images[name] = i
        loc = (4, 0, name) if isinstance(name, int) else (*self.binding(name), 0)
        self.dev.ok(self.lib.vg_bind_image(self.layout, *loc, i), str(name))

    def setup(self, w, h, focal, sun, rgb, flags=1):
        """Camera at the origin, looking down -Z. Reversed depth = 0.1 / metres."""
        if self.size != (w, h):
            for target, buf, _ in self.targets.values():
                self.lib.skin_release(target)
                self.lib.vg_buffer_free(buf)
            self.size = w, h
            for name, (fmt, dtype, n) in OUTPUTS.items():
                stride = np.dtype(dtype).itemsize * n
                i = self.dev.ok(self.lib.skin_target(w, h, fmt, stride), name)
                self.dev.ok(self.lib.vg_bind_image(self.layout, *self.binding(name), 0, i), name)
                buf, data = self.dev.buffer(h*w*stride)
                self.targets[name] = i, buf, np.frombuffer(data, dtype).reshape(h, w, n)
        c = self.c
        c[:] = bytes(len(c))
        struct.pack_into("<6f", c, 0, 1, 1, 1, 1, 1, 1)
        struct.pack_into("<II2f", c, 32, w, h, 1/w, 1/h)
        struct.pack_into("<16f", c, 176, w/(2*focal), 0, 0, 0, 0, h/(2*focal), 0, 0, 0, 0, 0, -1, 0, 0, 10, 0)
        struct.pack_into("<I", c, 252, 3)
        struct.pack_into("<5f", c, 268, 1, .028, .036, .049, 1)
        struct.pack_into("<8f", c, 1760, *sun, 1, *rgb, 1)
        struct.pack_into("<I", c, 1900, flags)
        struct.pack_into("<10f", c, 1936, 1, 1, .6, .4, 128, .1, .35, .2, .8, .06)
        struct.pack_into("<3I4x3fII", self.cluster, 0, 1, 1, 1, 1, 1, 1, 128, 128)
        struct.pack_into("<4f", self.cluster, 48, 1/w, 1/h, .1, 500)

    def dispatch(self, pipe):
        w, h = self.size
        self.lib.vg_cmd_bind_compute(pipe, self.layout)
        self.lib.vg_cmd_dispatch((w+7)//8, (h+7)//8, 1)

    def clear(self):
        self.feedback[:] = bytes(len(self.feedback))
        for i, _, _ in self.targets.values():
            self.lib.skin_cmd_clear(i)

    def draw(self, pipe):
        self.dev.begin()
        self.clear()
        self.dispatch(pipe)
        for i, buf, _ in self.targets.values():
            self.lib.vg_cmd_copy_image(i, buf)
        self.dev.submit()
        result = {key: a.copy() for key, (_, _, a) in self.targets.items()}
        result["feedback"] = np.frombuffer(self.feedback, "<u4").copy()
        return result


def differences(a, b, mask):
    """Compare stored bits, including alpha, signed zeros, and the entire shared feedback buffer."""
    errors = {}
    for key in a:
        dtype = f"u{a[key].itemsize}"
        diff = a[key].view(dtype) != b[key].view(dtype)
        if key != "feedback":
            diff = diff.any(axis=-1) & mask
        if diff.any():
            index = tuple(map(int, np.argwhere(diff)[0]))
            errors[key] = f"{diff.sum()} first {index} {a[key][index]} vs {b[key][index]}"
    return errors


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("mode", nargs="?", default="compare", choices=("controls", "compare", "reference", "noise", "payloads", "time", "portraits"))
    ap.add_argument("--size", choices=("2560x1440", "800x440"), default="2560x1440")
    ap.add_argument("--device", default="NVIDIA")
    ap.add_argument("--variant", type=int, choices=(0, 1))
    ap.add_argument("--validate", action="store_true")
    ap.add_argument("--cli", type=Path)
    args = ap.parse_args()
    if not os.environ.get("KILN_GAME") or not all((Path(os.environ["KILN_GAME"]) / f).is_file()
                                                  for f in ("enshrouded.kfc", "enshrouded.exe")):
        skip("set KILN_GAME to the game client folder")
    if args.mode == "portraits":
        if args.variant == 1:
            ap.error("portraits use the normal shader (--variant 0)")
        args.variant = 0
    if not os.environ.get("KILN_OUT"):
        ap.error("set KILN_OUT outside the checkout")
    out = Path(os.environ["KILN_OUT"]).resolve()
    if any(out.is_relative_to(p) for p in (ROOT, Path(os.environ["KILN_GAME"]).resolve())):
        ap.error("KILN_OUT must be outside the checkout and game")
    global np
    import numpy as np
    dev = device(args, out)
    try:
        if args.mode != "controls":
            if args.cli is None or not args.cli.is_file():
                ap.error("supply --cli PATH to subsurface_lighting_cli")
            args.cli = args.cli.resolve()
        renderer = Renderer(dev, args, out)
        w, h = map(int, args.size.split("x"))
        if args.mode in ("controls", "compare"):
            from subsurface_gpu_cases import check
            check(renderer, differences, args.mode == "controls")
        elif args.mode == "portraits":
            from subsurface_gpu_portrait import portraits
            portraits(renderer, out)
        elif args.mode == "time":
            from subsurface_gpu_time import measure
            measure(renderer, w, h)
        else:
            from subsurface_gpu_reference import reference, noise, payloads
            if args.mode == "reference":
                reference(renderer)
            elif args.mode == "noise":
                noise(renderer, w, h)
            else:
                payloads(renderer)
        errors = [f for f in dev.validation() if f["severity"] == "error"]
        if errors:
            raise AssertionError(errors)
        print("PASS", args.mode, dev.info)
    finally:
        dev.lib.vg_shutdown()


if __name__ == "__main__":
    main()
