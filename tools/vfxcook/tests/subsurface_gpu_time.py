# SPDX-License-Identifier: MIT
"""Timestamp just the lighting dispatch. All inputs and pipelines are resident."""
import math
import numpy as np
from subsurface_gpu_cases import DEFAULT, RGBA8UI, R32UI, light, pixel_word, unit


def measure(r, w, h):
    # Fill the screen with opaque, lit geometry. The central ellipse grows from
    # a distant head to an extreme close-up. At 100% even the corners are marked.
    y, x = np.ogrid[:h, :w]
    x = (x.astype(np.float32)+.5-w/2)
    y = (y.astype(np.float32)+.5-h/2)
    focal = h/(2*math.tan(math.radians(30)))
    r.setup(w, h, focal, unit(np.array([.7, .33, .6])), (3, 2.7, 2.4), 31)
    light(r, (.4, .2, 0), (1, .55, .2))
    color = np.empty((h, w, 4), np.uint8)
    color[:] = (132, 68, 44, 220)
    r.image("gbuffer0", color, 37)  # RGBA8 UNORM
    r.image("ssao", np.full((h, w), 213, np.uint8), 9)
    r.image("giIrradianceMap", np.full((h, w, 4), .34, np.float16), 97)
    r.image("shadowMask", np.where(x+y*.2 < -w*.25, 0, 255), 9)
    r.dev.begin()
    r.clear()
    r.dev.submit()

    def batch(pipe):
        r.dev.begin()
        for _ in range(4):
            r.lib.vg_cmd_barrier()
            r.dispatch(pipe)
        return r.dev.submit()/4

    for pct in (0, 5, 25, 100):
        radius = math.sqrt(w*h*max(pct, 5)/100/(math.pi*1.25)) if pct < 100 else .62*w
        a, b = x/radius, -y/(1.25*radius)
        t = a*a + b*b
        z = np.sqrt(np.maximum(0, 1-t))
        mask = (t <= 1) & (pct > 0)
        depth = np.where(t <= 1, max(.23, focal*.095/radius) - .09*z, 1.2)
        r.image("sceneDepth", .1/depth)
        # Pack the octahedral normal, roughness and hemisphere into A2B10G10R10.
        inv = 1 / (abs(a) + abs(b) + z)
        u = np.rint(511.5*(1+(a+b)*inv)).astype(np.uint32)
        v = np.rint(511.5*(1+(b-a)*inv)).astype(np.uint32)
        packed = np.where(t <= 1, u | (v << 10), np.uint32(512 | (512 << 10)))
        r.image("gbuffer1", packed | (532 << 20) | (3 << 30), 64)
        color[:] = (0, 120, 0, 0)
        color[..., 3] = mask.astype(np.uint8)*128
        r.image("gbuffer2", color, RGBA8UI)
        r.image("gbuffer3", np.where(mask, np.uint32(pixel_word(DEFAULT)), 0), R32UI)
        for v, (game, patch) in r.pipes.items():
            # At zero coverage interleave game/patch in alternating order.
            # Each batch has its own top/bottom timestamp pair, transfers excluded.
            pipes = {"patched": patch} if pct else {"game": game, "patched": patch}
            times = {k: [] for k in pipes}
            for i in range(49):
                for key in list(pipes)[::(-1 if i % 2 else 1)]:
                    ms = batch(pipes[key])
                    if i >= 8:
                        times[key].append(ms)
            for key, values in times.items():
                assert min(values) > 0
                lo, med, hi = np.percentile(values, [10, 50, 90])
                print(f"v{v} {w}x{h} {key} marked={mask.mean()*100:.4f}% {mask.sum()} "
                      f"41x4 median={med:.5f}ms p10={lo:.5f} p90={hi:.5f}", flush=True)
