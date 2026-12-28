# SPDX-License-Identifier: MIT
"""Synthetic G-buffers for the two DeferredLighting variants. All dimensions in metres."""
from collections import Counter
import struct
import numpy as np

RGBA32F, RGBA8UI, R32UI = 109, 41, 98
DEFAULT = 31 | (13 << 5) | (8 << 10) | (31 << 15) | (16 << 20)


def pixel_word(p):
    return (p & 255) | ((p & 0xff00) << 1) | ((p & 0xff0000) << 2) | ((1 + ((p >> 24) & 1)) << 27)


def unit(x):
    return x / np.maximum(np.linalg.norm(x, axis=-1, keepdims=True), 1e-12)


def encode(n, rough=.52):
    a = n / np.maximum(np.abs(n).sum(axis=-1, keepdims=True), 1e-12)
    result = np.empty((*n.shape[:-1], 4), np.float32)
    result[..., 0] = (a[..., 0]+a[..., 1]+1)/2
    result[..., 1] = (a[..., 1]-a[..., 0]+1)/2
    result[..., 2] = rough
    result[..., 3] = n[..., 2] >= 0
    return result


def light(r, pos, color, count=1, shadow=False, spot=False, picture=False, radius2=16):
    struct.pack_into("<I", r.buffer("lightCellData", 16), 0, (count-1) << 16)
    struct.pack_into("<Q", r.buffer("clusterCullingVisibleLightBits", 128), 0, (1 << count)-1)
    data = r.buffer("lightData", 52*64)
    flags = int(shadow) | (2 if spot else 0)
    for i in range(count):
        p = np.array(pos) + np.array([.012*i, 0, 0])
        struct.pack_into("<3fee6eI4e2eII", data, 52*i, *p, radius2, 0, color[1], color[0], 0, color[2], 0, 0,
                         0, 1, 0, 0, 0, -.1, 1.1, flags, 1 if picture else 0)
    if picture:
        r.image(1, np.full((8, 8, 4), (.9, .55, .3, 1)), RGBA32F)
    if shadow:
        # Instance zero maps to tile zero. Two depths in an exponential variance shadow atlas.
        b = r.buffer("manyLightsParameters", 96)
        struct.pack_into("<I", b, 0, 1)
        struct.pack_into("<2I8xI4xI", b, 16, 1, 1, 8, 1)
        struct.pack_into("<6f", b, 48, 1, 1, .005, .01, .0001, .001)
        r.buffer("lightInstanceMap", 2048*8)
        z = np.where(np.indices((8, 8))[0] < 4, .4, 3)
        r.image("shadowAtlas", np.stack((np.exp(z), np.exp(2*z), -np.exp(-z), np.exp(-2*z)), -1), RGBA32F)


def decal(r):
    struct.pack_into("<I", r.c, 300, 1)
    r.buffer("decalCellData", 16)
    struct.pack_into("<I", r.buffer("clusterCullingVisibleDecalBits", 128), 0, 1)
    # Inside the box, a tinted texture and a perturbed normal. Index 1, feedback base 16.
    rec = r.buffer("decalData", 112)
    struct.pack_into("<12f", rec, 0, .75, 0, 0, 0, 0, .75, 0, 0, 0, 0, -1, -1)
    struct.pack_into("<4f", rec, 64, .25, .2, .1, .45)
    struct.pack_into("<I", rec, 96, 1)
    struct.pack_into("<10I", r.buffer("decalMaterialData", 80), 40, 2, 3, 0, 0, 0, 0, 0, 16, 8, 0)
    r.image(2, np.full((4, 4, 4), (.9, .4, .5, .8)), RGBA32F)
    r.image(3, np.full((4, 4, 4), (.6, .4, 1, 1)), RGBA32F)


def scene(r, seed, debug=0):
    rng = np.random.default_rng(seed)
    w, h, focal = 128, 96, 130
    shape = h, w
    # Rotate through all feature combinations, including a wholly unmarked frame.
    fog, water, ao, gi = (bool(seed & bit) for bit in (1, 2, 4, 8))
    decals = seed % 5 == 3
    kind = ("none", "point", "shadow", "spot", "picture", "many")[seed % 6]
    flags = int(not fog) | 6*ao | 8*gi | 16*(kind != "none") | 64*water
    sun = unit(np.array([.8, -.5 if seed % 3 == 1 else .5, .35]))
    r.setup(w, h, focal, sun, (3, 2.3, 2), flags)
    struct.pack_into("<i3I", r.c, 1984, debug, int(debug == 6), int(debug == 7), int(debug == 8))
    struct.pack_into("<I", r.c, 2032, seed % 2)
    n = unit(rng.normal(size=(*shape, 3)))
    n[..., 2] = abs(n[..., 2])
    depth = rng.uniform(.082, .12, shape)
    if not (water or decals):
        depth[rng.random(shape) < .1] = 0
    sky = depth == 0
    albedo = rng.uniform(.05, .98, (*shape, 4))
    m = rng.integers(0, 256, (*shape, 4), dtype=np.uint8)
    tag = m[..., 3]
    tag[:] = rng.choice([0, 0, 0, 0, 1, 2, 4, 8, 16, 32, 64], size=shape)
    tag[sky] = 0
    m[..., 2][rng.random(shape) < .55] = 0
    mark = (~sky) & ((tag & 35) == 0) & (rng.random(shape) < (0 if seed == 0 else .35))
    tag[mark] |= 128
    glow = (~sky) & (~mark) & ((tag & 2) == 0) & (rng.random(shape) < .32)
    word = np.zeros(shape, np.uint32)
    word[glow] = (15 << 27) | rng.integers(256, 1 << 27, glow.sum(), dtype=np.uint32)
    word[tag == 2] = 0xff00ff48  # tangent along X
    word[mark] = pixel_word(rng.integers(0, 1 << 25, mark.sum(), dtype=np.uint32) | (1 << 15))
    shadow = rng.choice([0., .33, 1., 1.], size=shape)
    r.image("sceneDepth", depth)
    r.image("gbuffer0", albedo, RGBA32F)
    r.image("gbuffer1", encode(n, rng.uniform(.2, 1, shape)), RGBA32F)
    r.image("gbuffer2", m, RGBA8UI)
    r.image("gbuffer3", word, R32UI)
    r.image("shadowMask", shadow)
    if ao:
        r.image("ssao", rng.uniform(.2, 1, shape))
    if gi:
        r.image("giIrradianceMap", rng.uniform(.15, .6, (*shape, 4)), RGBA32F)
    if fog:
        struct.pack_into("<3f4x3f", r.c, 1904, .2, .2, .2, .5, .5, .5)
        r.image("fog3ShadowVolumeTexture", rng.uniform(.35, .9, (4, 4, 4)))
    if water:
        struct.pack_into("<I", r.c, 336, 1)
        struct.pack_into("<4f", r.c, 448, 1, 0, 0, 0)
        struct.pack_into("<4f", r.c, 464, 0, 1, 0, 0)
        b = r.buffer("waterShadowMapSamplingParameters", 640)
        struct.pack_into("<12f", b, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0)
        struct.pack_into("<3f4x2f8x3f", b, 592, 2, 1, 0, 1, 0, -.35, -.25, -.16)
        r.image("waterSurface", np.zeros((*shape, 4)), RGBA32F)
        r.image("waterDepth", np.full(shape, .22))
        r.image("waterCaustics", rng.uniform(.3, .75, (8, 8, 4)), RGBA32F)
    if kind != "none":
        light(r, (.2, .15, .15), (1.5, 1, .5), 40 if kind == "many" else 1,
              kind == "shadow", kind == "spot", kind == "picture")
    r.image("visibilityBufferA", np.full(shape, (1 << 27) | 8 if decals else 0), R32UI)
    if decals:
        decal(r)

    # Count actual unmarked pixels. Light counts exclude early exits and backfaces unless
    # the game's translucency path retains them. This counts shadow lookups before rejection.
    lit = ~sky & ~mark & ((tag & 1) == 0)
    t = m[..., 2] > 0
    pos = np.indices(shape)[::-1].transpose(1, 2, 0)
    pos = np.dstack(((pos+.5-(w/2, h/2)) / (focal, -focal), -np.ones(shape))) * (.1/np.maximum(depth, .001))[..., None]
    if decals:
        # Reconstruct the normal after the decal's depth fade, before the light tests.
        opacity = .45*.8*(1-abs(pos[..., 2:3]+1)**8)
        n = unit(n*(1-opacity) + np.array([.2, -.2, np.sqrt(.92)])*opacity)
    facing = (n * ((.2, .15, .15) - pos)).sum(axis=-1) > 0
    near = np.zeros_like(mark)
    near[:, 1:] |= mark[:, :-1]
    near[:, :-1] |= mark[:, 1:]
    near[1:] |= mark[:-1]
    near[:-1] |= mark[1:]
    cases = {"sky": sky, "unlit": tag == 1, "brushed": tag == 2, "legacy": tag == 32, "glow": glow,
             "T0": lit & ~t, "T+": lit & t, "sunlit": lit & (shadow > 0) & ((n @ sun) > 0),
             "shadowed": lit & (shadow == 0), "below": lit & (sun[1] < 0), "decal": ~sky & ~mark & decals,
             "beside": ~mark & near, "unmarked": ~mark, "marked": mark, "no_marks": (~mark) & (not mark.any())}
    for key, on in (("water", water), ("fog", fog), ("ao", ao), ("ambient", gi)):
        cases[key + ("+" if on else "-")] = lit
    if kind != "none":
        cases[kind] = lit & (facing | t)
    if debug:
        cases[f"debug{debug}"] = lit
    return ~mark, Counter({k: int(v.sum()) for k, v in cases.items()})


def check(r, differences, controls):
    failures = []
    for v, (game, other) in r.pipes.items():
        counts = Counter()
        changed = caught = 0
        cases = [(s, 0) for s in range(18)]
        if v:
            cases += [(1+(d % 17), d) for d in range(1, 53)]
        for seed, debug in cases:
            mask, actual = scene(r, seed, debug)
            counts.update(actual)
            a, b = r.draw(game), r.draw(game if controls else other)
            if controls and seed == debug == 0:
                # Flip a stored bit in each readback, even in the two zero-valued
                # outputs of an unlit pixel. The comparison must see every one.
                corrupt = {key: value.copy() for key, value in b.items()}
                for value in corrupt.values():
                    value.view(np.uint8).flat[0] ^= 1
                assert differences(a, corrupt, mask).keys() == a.keys()
            if actual["decal"]:
                assert a["feedback"].any(), "no feedback from decal"
            diff = differences(a, b, mask)
            if diff:
                failures.append((v, seed, debug, diff))
            if not debug:
                assert np.all(a["sceneColor"][..., 3] == 1)
                assert np.isfinite(a["sceneColor"]).all()
                assert np.isfinite(b["sceneColor"]).all() and b["sceneColor"].min() >= 0
                if controls:
                    bad = r.draw(other)
                    caught += int(((bad["sceneColor"] != a["sceneColor"]).any(-1) & mask).sum())
                    assert "sceneColor" in differences(a, bad, mask), "missed deliberate shader error"
                else:
                    changed += int(((b["sceneColor"] != a["sceneColor"]).any(-1) & ~mask).sum())
        print(f"v{v} {len(cases)} frames, wrong={caught}, changed marked={changed}, hits={dict(counts)}", flush=True)
        assert all(counts[k] for k in ("sky", "unlit", "brushed", "legacy", "glow", "T0", "T+", "sunlit",
                                        "shadowed", "below", "decal", "beside", "no_marks", "marked", "point",
                                        "shadow", "spot", "picture", "many", "water+", "water-", "fog+", "fog-",
                                        "ao+", "ao-", "ambient+", "ambient-"))
        assert controls or changed, "no effect on any marked pixel"
    if not controls:
        extremes(r, differences)
    if failures:
        raise AssertionError(f"{len(failures)} differing frames, first three {failures[:3]}")


def extremes(r, differences):
    """Odd-sized second view, mixed flags and exceptional data in half-float outputs."""
    w, h = 37, 23
    y, x = np.indices((h, w))
    tags = np.take(np.array([128, 0, 130, 160, 162, 128, 4], np.uint8), (x+y) % 7)
    mark = tags == 128
    material = np.zeros((h, w, 4), np.uint8)
    material[..., 3] = tags
    normal = np.zeros((h, w, 3))
    normal[..., 2] = 1
    r.image("sceneDepth", np.full((h, w), .1))
    r.image("shadowMask", np.ones((h, w)))
    r.image("gbuffer0", np.ones((h, w, 4)), RGBA32F)
    r.image("gbuffer1", encode(normal), RGBA32F)
    r.image("gbuffer2", material, RGBA8UI)
    r.image("gbuffer3", np.where(mark, pixel_word(DEFAULT), 0), R32UI)
    r.image("visibilityBufferA", np.zeros((h, w)), R32UI)
    for rgb in ((1., 2., 3.), (3e6, -1., 2.), (np.nan, np.inf, -np.inf)):
        r.setup(w, h, 512, (0, 0, 1), rgb)
        for v, (game, patch) in r.pipes.items():
            a, b = r.draw(game), r.draw(patch)
            diff = differences(a, b, ~mark)
            assert not diff, (v, rgb, diff)
            for name in ("sceneColor", "sceneBrightness"):
                got = b[name][mark]
                assert np.isfinite(got).all() and got.min() >= 0, (v, rgb, name, got[0])
            assert (b["sceneColor"][..., 3] == 1).all()
    print(f"second view {w}x{h}: finite marked output, {3*(~mark).sum()} identical unmarked per variant")
