# SPDX-License-Identifier: MIT
"""Independent prediction of light on a diffuse surface, from the scattering design.
With zero metal and reflectance, unit albedo and a sun of radiance pi, the
RGB result of DeferredLighting is exactly the three scattering factors.
"""
import math
import numpy as np
from subsurface_gpu_cases import DEFAULT, RGBA32F, RGBA8UI, R32UI, encode, light, pixel_word, unit


def smooth(x, a, b):
    t = np.clip((x-a)/(b-a), 0, 1)
    return t*t*(3-2*t)


def optics(word):
    color = np.maximum(1, (word >> np.arange(0, 15, 5)) & 31) / 31
    radius = .5 * 2**((word >> 20)*7/31)
    return color, radius*color, ((word >> 15) & 31)/31


def transmission(nl, thin, color, strength):
    # Thickness in radii: six (white, no light) down to a half (black).
    def left(radii):
        return np.exp(-radii/(1.42*color))
    return (.36 * strength * smooth(-nl, 0, .45))[:, None] * (left(6 - 5.5*thin[:, None]) - left(6))


def point(position, normal, thin, lamp, payload):
    color, reach, strength = optics(payload)
    delta = lamp-position
    d2 = (delta**2).sum(axis=-1)
    nl = (unit(delta)*normal).sum(axis=-1)
    x, k = nl[:, None], np.clip(reach/32, .01, .35)
    soft = np.where(x > k, x, np.maximum(0, x+k)**2 / (4*k))
    diffuse = (1-strength)*np.maximum(0, x) + strength*soft
    intensity = np.maximum(0, 1-(d2/16)**2)**2 / (d2+.125)
    return (diffuse+transmission(nl, thin, color, strength))*intensity[:, None]/math.pi


def sun(position, nl, shadow, thin, mark, focal, payload, samples=None, subset=None, offset=(0, 0)):
    """World positions and reach in mm. Half of the light leaves close by (0.3 of the reach),
    half over the whole reach, as two bell curves. The pixel itself stands for the innermost disc
    and each sample for its ring. For the dense reference, use 256 rings.
    """
    color, reach, strength = optics(payload)
    y, x = np.nonzero(mark) if subset is None else subset
    origin = position[y, x]*1000
    mm = -origin[:, 2]/focal
    px = max(reach)/mm
    energy = shadow * np.maximum(0, nl)
    center = energy[y, x, None]
    curves = 11/reach**2, 1/reach**2
    last = 1.8*max(reach)
    first = np.minimum(np.maximum(mm/math.sqrt(math.pi), .075*min(reach)), last/2)
    weight = sum(.5*(1-np.exp(-first[:, None]**2 * k)) for k in curves)
    total = weight*center
    turns = np.mod(52.9829189 * np.mod((x+offset[0])*.06711056 + (y+offset[1])*.00583715, 1), 1)
    angles = 2*math.pi*turns
    count = np.full(len(x), samples) if samples else np.clip((5+1.5*px).astype(int), 6, 20)

    def ring(t):
        return first + (last-first)*np.minimum(t, 1)**1.5

    for i in range(int(count.max())):
        radius = ring((i+.5)/count)/mm
        area = ring((i+1)/count)**2 - ring(i/count)**2
        phi = angles + i*2.399963
        u = x + np.rint(radius*np.cos(phi)).astype(int)
        v = y + np.rint(radius*np.sin(phi)).astype(int)
        ok = (i < count) & (u >= 0) & (v >= 0) & (u < mark.shape[1]) & (v < mark.shape[0])
        u, v = np.where(ok, u, x), np.where(ok, v, y)
        d2 = ((origin - position[v, u]*1000)**2).sum(axis=-1)
        w = sum(.5*k*np.exp(-d2[:, None]*k) for k in curves) * (area * ok * mark[v, u])[:, None]
        weight += w
        total += w * energy[v, u, None]
    light = total/weight
    # Colours that travel far get back three quarters of what they lost against the one that travels least.
    least = light[:, np.argmin(reach)][:, None]
    light += .75*np.maximum(0, least-light)
    scatter = center + (light-center)*strength*smooth(px, .7, 1.6)[:, None]
    return scatter + shadow[y, x, None]*transmission(nl[y, x], thin[y, x], color, strength)


def plane(w, h, focal, depth):
    y, x = np.indices((h, w), dtype=np.float32)
    return np.stack(((x+.5-w/2)/focal, (h/2-y-.5)/focal, -np.ones_like(x)), axis=-1)*depth[..., None]


def upload(r, depth, normal, mark, shadow, thin, payload=DEFAULT):
    h, w = mark.shape
    r.image("sceneDepth", np.where(depth > 0, .1/np.maximum(depth, .1), 0))
    r.image("shadowMask", shadow)
    r.image("gbuffer0", np.ones((h, w, 4), np.float32), RGBA32F)
    r.image("gbuffer1", encode(normal), RGBA32F)
    m = np.zeros((h, w, 4), np.uint8)
    m[..., 2] = thin
    m[..., 3] = mark.astype(np.uint8)*128
    r.image("gbuffer2", m, RGBA8UI)
    r.image("gbuffer3", np.where(mark, np.uint32(pixel_word(payload)), 0), R32UI)


def finite(out):
    for name, a in out.items():
        if not np.isfinite(a).all() or a.min() < 0:
            raise AssertionError(f"{name}: nonfinite or negative value at {np.argwhere(~np.isfinite(a) | (a < 0))[0]}")
    assert (out["sceneColor"][..., 3] == 1).all()


def reference(r):
    w, h, focal = 128, 64, 600
    y, x = np.indices((h, w))
    mark = (x % 29 != 0) & (y % 27 != 0)
    direction = unit(np.array([1., .2, .05]))
    normal = unit(np.stack(((x-64)/38, (y-32)/64, np.ones_like(x)), -1))
    shadow = np.where((x > 92) & (x < 102), 0., 1.)
    thin = np.where(y < 32, 0, x % 4 * 85).astype(np.uint8)
    for name, z, payload in (("sun", .5, DEFAULT), ("fade", 3.25, DEFAULT), ("far", 8., DEFAULT),
                             ("partial", 1., DEFAULT-(17 << 15)), ("point", 1., DEFAULT)):
        depth = np.full_like(x, z, dtype=float)
        depth[y >= 50] *= 1.15  # reject an apparently adjacent surface
        pos = plane(w, h, focal, depth)
        if name == "point":
            lamp = np.array([.82, .1, -.92])
            r.setup(w, h, focal, direction, (0, 0, 0), 17)
            light(r, lamp, (1, 1, 1))
            want = point(pos[mark], normal[mark], thin[mark]/255, lamp, payload)
        else:
            r.setup(w, h, focal, direction, (math.pi,)*3)
            want = sun(pos, normal @ direction, shadow, thin/255, mark, focal, payload)
        upload(r, depth, normal, mark, shadow, thin, payload)
        for v, (_, pipe) in r.pipes.items():
            out = r.draw(pipe)
            finite(out)
            got = out["sceneColor"][mark, :3].astype(float)
            err = abs(got-want)
            idx = np.unravel_index(err.argmax(), err.shape)[0]
            print(f"v{v} {name} n={len(got)} mean={err.mean():.7g} max={err.max():.7g} "
                  f"p99={np.percentile(err,99):.7g} worst={got[idx]} ref={want[idx]}")
            # Half-float output and rounding to discrete texels. A different tap can
            # move an individual edge pixel, but should not move a whole neighbourhood.
            assert err.mean() < .0006 and np.percentile(err, 99) < .002 and err.max() < .1


def payloads(r):
    """All 2^25 words, including the strength-zero values the model patch never emits."""
    w, h = 1024, 1024
    y, x = np.indices((h, w), dtype=np.float32)
    direction = unit(np.array([1., .1, .01]))
    r.setup(w, h, 950, direction, (2, 1.8, 1.6), 17)
    light(r, (-.9, 0, -.8), (2, 1.5, 1.2))
    normal = unit(np.stack((x%11-5, y%7-3, np.ones_like(x)), -1))
    mark = np.ones((h, w), bool)
    upload(r, np.ones((h, w), np.float32), normal, mark, (y%3)*.5, (x+13*y)%256)
    low = np.arange(w*h, dtype=np.uint32).reshape(h, w)
    for v, (_, pipe) in r.pipes.items():
        peak = 0
        for k in range(32):
            r.image("gbuffer3", pixel_word(low | (k << 20)), R32UI)
            out = r.draw(pipe)
            finite(out)
            peak = max(peak, float(out["sceneColor"][..., :3].max()))
        print(f"v{v} finite and nonnegative over {32*w*h} payloads, RGB peak {peak}", flush=True)


def display(a):
    return (-np.expm1(-np.maximum(0, a)*1.25))**(1/2.2)


def noise(r, w, h):
    # Restrict the CPU integration to the projected sphere. The GPU gets a full frame.
    focal = h/(2*math.tan(math.radians(30)))
    sun_dir = unit(np.array([.9, .28, .32]))
    r.setup(w, h, focal, sun_dir, (math.pi,)*3)
    for z in (.5, 1, 2, 4, 8):
        radius = .1
        side = 2*math.ceil(focal*radius/(z-radius)+2)
        ray = plane(side, side, focal, np.ones((side, side)))
        a = (ray**2).sum(-1)
        det = z*z-a*(z*z-radius*radius)
        mask = det > 0
        depth = (z-np.sqrt(np.maximum(0, det)))/a
        p = ray * depth[..., None]
        normal = unit(p + [0, 0, z])
        nl = normal @ sun_dir
        # Include a cast shadow across a lit cheek as well as the smooth terminator.
        shadow = (p[..., 1] < .035).astype(float)
        yy, xx = (h-side)//2, (w-side)//2
        crop = np.s_[yy:yy+side, xx:xx+side]
        def full(a):
            dst = np.zeros((h, w, *a.shape[2:]), np.float32)
            dst[crop] = a
            return dst
        upload(r, full(depth*mask), full(normal), full(mask).astype(bool), full(shadow), 0)
        y, x = np.nonzero(mask)
        # Sample evenly across the projected area with a reproducible random subset.
        if len(y) > 16000:
            keep = np.random.default_rng(17).choice(len(y), 16000, replace=False)
            y, x = y[keep], x[keep]
        ref = sun(p, nl, shadow, np.zeros_like(nl), mask, focal, DEFAULT, 256, (y, x), (xx, yy))
        for v, (_, pipe) in r.pipes.items():
            out = r.draw(pipe)
            finite(out)
            lit = out["sceneColor"][crop][y, x, :3].astype(float)
            # Typical diffuse skin with a small ambient fill, same exposure as portraits.
            def mapped(e):
                return display((.09 + e)*[.55, .26, .17])
            err = abs(mapped(lit)-mapped(ref))*100
            print(f"v{v} {w}x{h} sphere {z}m n={len(y)} display % RMS={np.sqrt((err**2).mean()):.5f} "
                  f"p99={np.percentile(err,99):.5f} max={err.max():.5f}", flush=True)
