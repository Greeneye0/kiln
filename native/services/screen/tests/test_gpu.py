#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln.screen's pass on a real GPU, headless: no window, no game. The same pass.cpp and core.cpp as kiln-screen.dll.

    native/services/screen/tests/build.sh
    python3 native/services/screen/tests/test_gpu.py --device NVIDIA --validate
    python3 native/services/screen/tests/test_gpu.py --device RADV --validate

Every image that comes out is compared with a reference written here in Python, not with what the shader computes. Failures are real calls that
return errors, made by a wrapped vkGetDeviceProcAddr. Every wait has a timeout: a timeout or a lost device outside a requested failure ends the
process with exit code 3. Results go to $KILN_OUT/screen-gpu/<device>/result.json.
"""
import argparse
import ctypes
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
SHADERS = HERE.parent / "shaders"
OUT = Path(os.environ.get("KILN_OUT", Path(tempfile.gettempdir()) / "kiln-screen-gpu"))

UNORM_BGRA, UNORM_RGBA, SRGB_BGRA, SRGB_RGBA, A2B10, FLOAT16 = 44, 37, 50, 43, 64, 97
CS_SRGB, CS_HDR10, CS_SCRGB = 0, 1000104008, 1000104002
TRANSFER_SRC, COLOR_ATTACHMENT = 0x1, 0x10
OOM, DEVICE_LOST, TIMEOUT = -2, -4, 2

ap = argparse.ArgumentParser()
ap.add_argument("--device", default="NVIDIA")
ap.add_argument("--validate", action="store_true", help="under VK_LAYER_KHRONOS_validation with synchronization validation. Stops if the layer is missing")
ap.add_argument("--bench", action="store_true", help="only the cost: frames back to back without the host's copies, 300 a case, at 1080p, 1440p and 4K")
args = ap.parse_args()

fails = 0
results = {"checks": [], "cost": {}}


def check(ok, what):
    global fails
    print(("PASS " if ok else "FAIL ") + what, flush=True)
    results["checks"].append({"ok": bool(ok), "what": what})
    if not ok:
        fails += 1


class Effect(ctypes.Structure):
    _fields_ = [("size", ctypes.c_uint32), ("order", ctypes.c_int32), ("strength", ctypes.c_float), ("fade_in", ctypes.c_float), ("seconds", ctypes.c_float),
                ("fade_out", ctypes.c_float), ("exposure", ctypes.c_float), ("contrast", ctypes.c_float), ("saturation", ctypes.c_float), ("gamma", ctypes.c_float),
                ("temperature", ctypes.c_float), ("tint", ctypes.c_float * 4), ("vignette", ctypes.c_float * 4), ("vignette_radius", ctypes.c_float),
                ("vignette_softness", ctypes.c_float), ("fill", ctypes.c_float * 4)]


class Backdrop(ctypes.Structure):
    _fields_ = [("size", ctypes.c_uint32), ("mode", ctypes.c_uint32), ("strength", ctypes.c_float), ("fade_in", ctypes.c_float), ("fade_out", ctypes.c_float),
                ("saturation", ctypes.c_float), ("tint", ctypes.c_float * 4), ("darken", ctypes.c_float * 4), ("vignette", ctypes.c_float * 4),
                ("vignette_radius", ctypes.c_float), ("vignette_softness", ctypes.c_float)]


BLUR, DIM = 1, 2


def backdrop(**kw):
    """kiln_screen_backdrop_defaults, then the fields asked for."""
    b = Backdrop(size=ctypes.sizeof(Backdrop), mode=BLUR, strength=1, fade_in=0.22, fade_out=0.15, saturation=0.72, vignette_radius=0.3, vignette_softness=0.9)
    b.tint[:] = [192 / 255, 192 / 255, 192 / 255, 1]
    b.darken[:] = [144 / 255, 144 / 255, 144 / 255, 112 / 255]
    b.vignette[:] = [16 / 255, 20 / 255, 30 / 255, 0.53]
    for k, v in kw.items():
        if k in ("tint", "darken", "vignette"):
            getattr(b, k)[:] = v
        else:
            setattr(b, k, v)
    return b


def effect(**kw):
    """kiln_screen_effect_defaults, then the fields asked for. A colour is (r, g, b, amount)."""
    e = Effect(size=ctypes.sizeof(Effect), strength=1, seconds=-1, contrast=1, saturation=1, gamma=1, vignette_radius=0.5, vignette_softness=0.5)
    e.tint[:] = [1, 1, 1, 0]
    for k, v in kw.items():
        if k in ("tint", "vignette", "fill"):
            getattr(e, k)[:] = v
        else:
            setattr(e, k, v)
    return e


# ---- the reference: the block's meaning, on numpy arrays of linear Rec.709 ------------------------------------------------------------------------
def srgb_decode(v):
    return np.where(v <= 0.04045, v / 12.92, ((v + 0.055) / 1.055) ** 2.4)


def srgb_encode(c):
    c = np.clip(c, 0, 1)
    return np.where(c <= 0.0031308, c * 12.92, 1.055 * c ** (1 / 2.4) - 0.055)


M1, M2, C1, C2, C3 = 0.1593017578125, 78.84375, 0.8359375, 18.8515625, 18.6875
TO_2020 = np.array([[0.6274040, 0.3292820, 0.0433136], [0.0690970, 0.9195400, 0.0113612], [0.0163916, 0.0880132, 0.8955950]])
FROM_2020 = np.array([[1.6604910, -0.5876411, -0.0728499], [-0.1245505, 1.1328999, -0.0083494], [-0.0181508, -0.1005789, 1.1187297]])
PQ_WHITE = 10000 / 203


def pq_decode(v):
    p = np.clip(v, 0, 1) ** (1 / M2)
    return (np.maximum(p - C1, 0) / (C2 - C3 * p)) ** (1 / M1)


def pq_encode(l):
    y = np.clip(l, 0, 1) ** M1
    return ((C1 + C2 * y) / (1 + C3 * y)) ** M2


def lin(v):
    return float(srgb_decode(np.array(v, dtype=np.float64)))


def signed_pow(v, k):
    return np.sign(v) * np.abs(v) ** k


def apply_effect(e, c, edge, weight=None):
    """One effect over `c`. Written from what the header promises for each field, apart from the shader."""
    weight = e.strength if weight is None else weight
    red, blue = 1 + 0.25 * e.temperature, 1 - 0.25 * e.temperature
    luma = 0.2126 * red + 0.7152 + 0.0722 * blue
    out = c * 2.0 ** e.exposure * np.array([red, 1, blue]) / luma
    out = 0.18 * signed_pow(out / 0.18, e.contrast)
    grey = (out @ np.array([0.2126, 0.7152, 0.0722]))[..., None]
    out = grey + (out - grey) * e.saturation
    out = signed_pow(out, 1 / e.gamma)
    tint = np.array([lin(e.tint[i]) for i in range(3)])
    out = out + (out * tint - out) * e.tint[3]
    r0, r1 = e.vignette_radius, e.vignette_radius + e.vignette_softness
    x = np.clip((edge - r0) / (r1 - r0), 0, 1)
    v = (x * x * (3 - 2 * x))[..., None] * e.vignette[3]
    out = out + (np.array([lin(e.vignette[i]) for i in range(3)]) - out) * v
    out = out + (np.array([lin(e.fill[i]) for i in range(3)]) - out) * e.fill[3]
    return c + (out - c) * weight


# ---- the backdrop's reference: shaders/backdrop.hlsl's steps written again from kiln_screen.h and chain.h, apart from the shader ------------------
SIGMA = 1.2
GAUSS = np.array([np.exp(-k * k / (2 * SIGMA * SIGMA)) for k in range(5)])
GAUSS = GAUSS / (GAUSS[0] + 2 * GAUSS[1:].sum())
CLIP_T, CLIP_S = 0.6, 0.4


SCRGB_WHITE = 203 / 80  # the backdrop reads scRGB (1.0 = 80 cd/m2) with HDR10's SDR white, 203 cd/m2, as 1.0


def shader_transfer(fmt, cs):
    """What the backdrop reads the swapchain's values as: 0 linear (the view decodes sRGB formats), 1 sRGB in UNORM, 2 PQ, 3 scRGB at 203 cd/m2."""
    return 0 if fmt in (SRGB_BGRA, SRGB_RGBA) else 3 if fmt == FLOAT16 else (2 if cs == CS_HDR10 else 1)


def t_decode(t, v):
    """The swapchain's linear values (what Screen.decode gives) into the backdrop's light: scRGB scaled to HDR10's white."""
    return v / SCRGB_WHITE if t == 3 else v


def t_encode(t, c):
    if t == 1:
        return srgb_encode(c)
    if t == 2:
        return pq_encode(np.maximum(c @ TO_2020.T, 0) / PQ_WHITE)
    if t == 3:
        return c * SCRGB_WHITE
    return c


def soft_clip(c):
    m = c.max(axis=2, keepdims=True)
    over = m - CLIP_T
    scale = np.where(over > 0, (CLIP_T + CLIP_S * np.maximum(over, 0) / (CLIP_S + np.maximum(over, 0))) / np.where(m > 0, m, 1), 1.0)
    return c * scale


def halve(c):
    """2x2 averages; an odd edge repeats its last row or column."""
    h, w = c.shape[:2]
    hh, ww = (h + 1) // 2, (w + 1) // 2
    ys = np.minimum(np.arange(2 * hh), h - 1)
    xs = np.minimum(np.arange(2 * ww), w - 1)
    c = c[ys][:, xs]
    return c.reshape(hh, 2, ww, 2, 3).mean(axis=(1, 3))


def gauss(c, axis):
    n = c.shape[axis]
    out = c * GAUSS[0]
    for k in range(1, 5):
        idx_p = np.minimum(np.arange(n) + k, n - 1)
        idx_m = np.maximum(np.arange(n) - k, 0)
        out = out + (np.take(c, idx_p, axis=axis) + np.take(c, idx_m, axis=axis)) * GAUSS[k]
    return out


def upsample(c, h, w):
    """A bilinear read at each texel's centre halved, clamped at the edges, as the sampler does."""
    sh, sw = c.shape[:2]
    y = (np.arange(h) + 0.5) * 0.5 - 0.5
    x = (np.arange(w) + 0.5) * 0.5 - 0.5
    y0, x0 = np.floor(y).astype(int), np.floor(x).astype(int)
    fy, fx = (y - y0)[:, None, None], (x - x0)[None, :, None]
    y0c, y1c = np.clip(y0, 0, sh - 1), np.clip(y0 + 1, 0, sh - 1)
    x0c, x1c = np.clip(x0, 0, sw - 1), np.clip(x0 + 1, 0, sw - 1)
    top = c[y0c][:, x0c] * (1 - fx) + c[y0c][:, x1c] * fx
    bottom = c[y1c][:, x0c] * (1 - fx) + c[y1c][:, x1c] * fx
    return top * (1 - fy) + bottom * fy


def look(b, c, px, py, W, H):
    """Saturation, the gain (tint and darkener multiplying in linear light), the vignette; at swapchain positions px, py (pixels)."""
    grey = (c @ np.array([0.2126, 0.7152, 0.0722]))[..., None]
    c = grey + (c - grey) * b.saturation
    gain = np.array([(1 + (lin(b.tint[i]) - 1) * b.tint[3]) * (1 + (lin(b.darken[i]) - 1) * b.darken[3]) for i in range(3)])
    c = c * gain
    aspect = W / H
    xx, yy = np.meshgrid(px / W - 0.5, py / H - 0.5)
    edge = np.sqrt((xx * aspect) ** 2 + yy ** 2) / (0.5 * np.sqrt(aspect * aspect + 1))
    r0, r1 = b.vignette_radius, b.vignette_radius + b.vignette_softness
    x = np.clip((edge - r0) / (r1 - r0), 0, 1)
    v = (x * x * (3 - 2 * x))[..., None] * b.vignette[3]
    return c + (np.array([lin(b.vignette[i]) for i in range(3)]) - c) * v


def blur_values(b, linear, t, exposure=1.0):
    """What the blur's last step writes (the shader's values: encoded for t 1 and 2, linear for t 0, scRGB for t 3), at full weight. exposure:
    the levelling's gain that frame (exposure.h), multiplying the look's gain."""
    H, W = linear.shape[:2]
    l1 = halve(soft_clip(t_decode(t, linear)))
    l2 = halve(l1)
    l3 = halve(l2)
    l3 = gauss(gauss(l3, 1), 0) * exposure
    h3, w3 = l3.shape[:2]
    l3 = t_encode(t, look(b, l3, (np.arange(w3) + 0.5) * 8, (np.arange(h3) + 0.5) * 8, W, H))
    up2 = upsample(l3, *l2.shape[:2])
    up1 = upsample(up2, *l1.shape[:2])
    return upsample(up1, H, W)


# ---- the blur's exposure levelling (exposure.h), written again: the tuning is read from exposure.h, the rest is the description's -------------
_tuning = re.search(r"kExposureTuning\{([^}]*)\}", (HERE.parent / "exposure.h").read_text()).group(1)
EXP_TARGET, EXP_STRENGTH, EXP_MIN, EXP_MAX, EXP_TAU, EXP_GAP = (float(v.strip().rstrip("f")) for v in _tuning.split(","))
EXP_FLOOR = 1 / 4096


def measure_ref(linear, t):
    """The frame's mean log2 luminance: every texel of the decoded, soft-clipped eighth has equal weight. The GPU partitions it into
    a 16x16 grid and reduces by block counts; this reference averages directly so it also catches a biased partition."""
    l3 = halve(halve(halve(soft_clip(t_decode(t, linear)))))
    lum = np.log2(np.maximum(l3 @ np.array([0.2126, 0.7152, 0.0722]), EXP_FLOOR))
    return float(np.mean(lum))


def gain_for(adapted):
    return float(np.clip(2 ** ((np.log2(EXP_TARGET) - adapted) * EXP_STRENGTH), EXP_MIN, EXP_MAX))


class ExposureModel:
    """Exposure::measured and what reaches the frames: a frame's measurement is read back when its image comes round again (`images` frames
    later, before that frame is recorded). Every frame here is drawn, so images come round in order."""

    def __init__(self, images):
        self.images, self.pending, self.adapted, self.last = images, [], None, 0.0

    def frame(self, now, value):
        """One blurred frame at `now` of a picture whose measurement is `value`: the gain it is drawn with."""
        if len(self.pending) >= self.images:
            when, v = self.pending.pop(0)
            dt = when - self.last
            if self.adapted is None or dt < 0 or dt > EXP_GAP:
                self.adapted = v
            else:
                self.adapted += (v - self.adapted) * (1 - np.exp(-dt / EXP_TAU))
            self.last = when
        self.pending.append((now, value))
        return 1.0 if self.adapted is None else gain_for(self.adapted)


def dim_linear(b, linear, weight=1.0, t=0):
    """The dim, in the swapchain's linear values (t 3: in scRGB's, the look worked at HDR10's white)."""
    H, W = linear.shape[:2]
    if t == 3:
        return dim_linear(b, linear / SCRGB_WHITE, weight) * SCRGB_WHITE
    return linear + (look(b, linear, np.arange(W) + 0.5, np.arange(H) + 0.5, W, H) - linear) * weight


FORMATS = {
    "B8G8R8A8_UNORM": (UNORM_BGRA, CS_SRGB),
    "R8G8B8A8_UNORM": (UNORM_RGBA, CS_SRGB),
    "B8G8R8A8_SRGB": (SRGB_BGRA, CS_SRGB),
    "A2B10G10R10_UNORM HDR10": (A2B10, CS_HDR10),
    "R16G16B16A16_SFLOAT scRGB": (FLOAT16, CS_SCRGB),
}


def packer(fmt):
    """(bytes per pixel, encoded values -> bytes, bytes -> encoded values, one step of the format, the transfer's decode and encode)."""
    if fmt in (UNORM_BGRA, SRGB_BGRA, UNORM_RGBA, SRGB_RGBA):
        order = [2, 1, 0, 3] if fmt in (UNORM_BGRA, SRGB_BGRA) else [0, 1, 2, 3]

        def pack(v):
            b = np.rint(np.clip(v, 0, 1) * 255).astype(np.uint8)
            a = np.full(b.shape[:2] + (1,), 255, np.uint8)
            return np.concatenate([b, a], axis=2)[..., order].tobytes()

        def unpack(raw, w, h):
            b = np.frombuffer(raw, np.uint8).reshape(h, w, 4)[..., order]
            return b[..., :3] / 255.0, b[..., 3] / 255.0
        return 4, pack, unpack, 1 / 255, srgb_decode, srgb_encode
    if fmt == A2B10:
        def pack(v):
            b = np.rint(np.clip(v, 0, 1) * 1023).astype(np.uint32)
            return ((3 << 30) | (b[..., 2] << 20) | (b[..., 1] << 10) | b[..., 0]).astype(np.uint32).tobytes()

        def unpack(raw, w, h):
            p = np.frombuffer(raw, np.uint32).reshape(h, w)
            return np.stack([p & 1023, (p >> 10) & 1023, (p >> 20) & 1023], axis=2) / 1023.0, (p >> 30) / 3.0
        return 4, pack, unpack, 1 / 1023, (lambda v: pq_decode(v) @ FROM_2020.T * PQ_WHITE), (lambda c: pq_encode(np.maximum(c @ TO_2020.T, 0) / PQ_WHITE))
    if fmt == FLOAT16:
        def pack(v):
            a = np.ones(v.shape[:2] + (1,))
            return np.concatenate([v, a], axis=2).astype(np.float16).tobytes()

        def unpack(raw, w, h):
            b = np.frombuffer(raw, np.float16).reshape(h, w, 4).astype(np.float64)
            return b[..., :3], b[..., 3]
        return 8, pack, unpack, 1 / 512, (lambda v: v), (lambda c: c)
    raise ValueError(fmt)


def edge_of(w, h):
    x, y = np.meshgrid((np.arange(w) + 0.5) / w - 0.5, (np.arange(h) + 0.5) / h - 0.5)
    aspect = w / h
    return np.sqrt((x * aspect) ** 2 + y ** 2) / (0.5 * np.sqrt(aspect * aspect + 1))


def test_image(w, h, seed=7, hdr=False):
    """Encoded values: every level of a channel in the top rows, then noise."""
    rng = np.random.default_rng(seed)
    v = rng.random((h, w, 3))
    ramp = np.linspace(0, 1, w)
    v[0] = np.stack([ramp, ramp, ramp], axis=1)
    v[1] = np.stack([ramp, ramp[::-1], np.full(w, 0.5)], axis=1)
    return v * (1.5 if hdr else 1)


# ---- the runner ----------------------------------------------------------------------------------------------------------------------------------
lib = ctypes.CDLL(str(OUT / "libscreengpu.so"))
lib.sg_inject.argtypes = [ctypes.c_char_p, ctypes.c_int, ctypes.c_int]
lib.sg_tag.argtypes = [ctypes.c_char_p]
lib.sg_validation_report.argtypes = [ctypes.c_char_p, ctypes.c_int]
lib.sg_frame.argtypes = [ctypes.c_char_p, ctypes.c_char_p, ctypes.c_int, ctypes.c_double, ctypes.POINTER(ctypes.c_int)]
lib.sg_cpu_us.restype = ctypes.c_double
lib.sg_gpu_us.restype = ctypes.c_double
lib.sg_set_strength.argtypes = [ctypes.c_uint32, ctypes.c_float]
lib.sg_play.argtypes = [ctypes.POINTER(Effect)]
lib.sg_play.restype = ctypes.c_uint32
lib.sg_stop.argtypes = [ctypes.c_uint32, ctypes.c_int]
lib.sg_playing.argtypes = [ctypes.c_uint32]
lib.sg_target.argtypes = [ctypes.c_int] * 6 + [ctypes.c_uint32]
lib.sg_log.argtypes = [ctypes.c_char_p, ctypes.c_int]
lib.sg_surface_formats.argtypes = [ctypes.c_char_p, ctypes.c_int]
lib.sg_status.argtypes = [ctypes.POINTER(ctypes.c_int)] * 3 + [ctypes.POINTER(ctypes.c_uint64)] * 2 + [ctypes.POINTER(ctypes.c_double), ctypes.c_char_p, ctypes.c_int]
lib.sg_backdrop.argtypes = [ctypes.POINTER(Backdrop), ctypes.c_int]
lib.sg_bench.argtypes = [ctypes.c_int]
lib.sg_backdrop_smoothing.argtypes = [ctypes.c_float]
lib.sg_backdrop_exposure_on.argtypes = [ctypes.c_int]
if hasattr(lib, "sg_backdrop_exposure"):
    lib.sg_backdrop_exposure.argtypes = [ctypes.POINTER(ctypes.c_int)] * 2 + [ctypes.POINTER(ctypes.c_float)] * 4 + [ctypes.POINTER(ctypes.c_uint32)]
lib.sg_backdrop_budget.argtypes = [ctypes.c_float]
lib.sg_hold.argtypes = [ctypes.c_int]
lib.sg_held_frame.argtypes = [ctypes.c_int, ctypes.c_double, ctypes.POINTER(ctypes.c_int)]
lib.sg_fence_waits.argtypes = [ctypes.POINTER(ctypes.c_uint64)]
lib.sg_backdrop_status.argtypes = [ctypes.POINTER(ctypes.c_int), ctypes.POINTER(ctypes.c_int), ctypes.POINTER(ctypes.c_float), ctypes.POINTER(ctypes.c_uint64),
                                   ctypes.c_char_p, ctypes.c_int]


def fatal(what):
    print(f"stopping: {what}", flush=True)
    sys.exit(3)


def ok(r, what):
    if lib.sg_lost():
        fatal(f"{what}: lost device or timeout ({lib.sg_lost()})")
    if r < 0:
        fatal(f"{what}: {r}")
    return r


def findings():
    n = lib.sg_validation_report(None, 0)
    buf = ctypes.create_string_buffer(n + 1)
    lib.sg_validation_report(buf, n + 1)
    out = []
    for line in buf.value.decode(errors="replace").splitlines():
        sev, count, id_, tag, text = line.split("\t", 4)
        out.append(dict(severity=sev, count=int(count), id=id_, first_during=tag, message=text))
    return out


def tag(text):
    lib.sg_tag(text.encode())


def status():
    off, ready, transfer = ctypes.c_int(), ctypes.c_int(), ctypes.c_int()
    frames, skipped = ctypes.c_uint64(), ctypes.c_uint64()
    ms = ctypes.c_double()
    reason = ctypes.create_string_buffer(256)
    lib.sg_status(off, ready, transfer, frames, skipped, ms, reason, 256)
    return dict(off=bool(off.value), ready=bool(ready.value), transfer=transfer.value, frames=frames.value, skipped=skipped.value, pipeline_ms=ms.value, reason=reason.value.decode())


def bd_status():
    off, blur, ms, frames = ctypes.c_int(), ctypes.c_int(), ctypes.c_float(), ctypes.c_uint64()
    reason = ctypes.create_string_buffer(256)
    lib.sg_backdrop_status(off, blur, ms, frames, reason, 256)
    return dict(off=bool(off.value), blur=bool(blur.value), gpu_ms=ms.value, frames=frames.value, reason=reason.value.decode())


def ask(b):
    return lib.sg_backdrop(ctypes.byref(b), 0)


def exposure():
    """The blur's exposure levelling now (Chain::exposure). Without it (a runner from before it): off, gain 1."""
    f = getattr(lib, "sg_backdrop_exposure", None)
    if f is None:
        return dict(on=False, seeded=False, gain=1.0, used=1.0, adapted=0.0, measured=0.0, measurements=0)
    on, seeded = ctypes.c_int(), ctypes.c_int()
    gain, used, adapted, measured = ctypes.c_float(), ctypes.c_float(), ctypes.c_float(), ctypes.c_float()
    n = ctypes.c_uint32()
    f(on, seeded, gain, used, adapted, measured, n)
    return dict(on=bool(on.value), seeded=bool(seeded.value), gain=gain.value, used=used.value, adapted=adapted.value, measured=measured.value,
                measurements=n.value)


def used():
    """The gain the last blurred frame was drawn with."""
    return exposure()["used"]


def let_go(immediate=1):
    return lib.sg_backdrop(None, immediate)


def log_text():
    n = lib.sg_log(None, 0)
    buf = ctypes.create_string_buffer(n + 1)
    lib.sg_log(buf, n + 1)
    return buf.value.decode()


class Screen:
    """A target and its formats' packing. frame() is one present."""

    def __init__(self, name_or_fmt, w, h, kind=0, count=3, usage=0, cs=None):
        fmt, space = FORMATS[name_or_fmt] if isinstance(name_or_fmt, str) else (name_or_fmt, cs if cs is not None else CS_SRGB)
        self.w, self.h, self.fmt, self.cs = w, h, fmt, space
        self.bpp, self.pack, self.unpack, self.step, self.decode, self.encode = packer(fmt)
        self.images = ok(lib.sg_target(fmt, space, w, h, kind, count, usage), f"target {fmt}/{space}")
        self.now = 1000.0

    def raw(self, encoded, now=None):
        data = self.pack(encoded)
        out = ctypes.create_string_buffer(len(data))
        drew = ctypes.c_int()
        ok(lib.sg_frame(data, out, self.bpp, self.now if now is None else now, drew), "frame")
        return out.raw, bool(drew.value)

    def frame(self, encoded, now=None):
        raw, drew = self.raw(encoded, now)
        rgb, _ = self.unpack(raw, self.w, self.h)
        return rgb, drew

    def until_drawn(self, encoded, now=None, seconds=20):
        """Frames go on, showing the game's picture, until the pass has built on its own thread and drawn."""
        t0 = time.monotonic()
        while time.monotonic() - t0 < seconds:
            got, drew = self.frame(encoded, now)
            if drew:
                return got
            if status()["off"]:
                return None
            time.sleep(0.001)
        fatal("the pass did not draw within its time")


def compare(screen, got, expected, what):
    """`expected` in linear, as the shader works. A value passes within one step of the format. Where it isn't, it has to be within 0.5% of its
    pixel's brightest channel in light (1.5% on a format with sRGB in hardware, below): a channel near zero next to much brighter ones comes
    from a difference of large numbers (saturation, the Rec.2020 matrices). Those are many steps in code values and little in light."""
    want = screen.encode(expected)
    if screen.fmt == FLOAT16:
        # half floats: a step is relative to the value
        worst = float(np.max(np.abs(got - want) / np.maximum(np.abs(want), 0.01)))
        check(worst < 0.002, f"{what}: within 0.2% of the reference (worst {worst * 100:.3f}%)")
        return
    steps = np.abs(got - want) / screen.step
    light = pq_decode if screen.fmt == A2B10 else srgb_decode
    lg, lw = light(got), light(want)
    peak = np.maximum(np.max(np.maximum(lg, lw), axis=2, keepdims=True), 1e-3)
    rel = np.abs(lg - lw) / peak
    off = steps > 1.0
    # With sRGB in hardware the GPU decodes the frame, and both GPUs here differ from the formula by a fraction of a step (scaling alone stays
    # within 0.8 of a step). A saturation of 1.8 multiplies that difference in the channels it pulls apart: measured up to 1.05% of a pixel's peak.
    bound = 0.015 if screen.fmt in (SRGB_BGRA, SRGB_RGBA) else 0.005
    bad = off & (rel > bound)
    note = f"; {int(off.sum())} values more than a step off, worst {float(rel[off].max()) * 100:.3f}% in light" if off.any() else ""
    check(not bad.any(), f"{what}: within a step of the reference (worst {float(steps.max()):.2f}){note}")


info = ctypes.create_string_buffer(512)
r = lib.sg_init(args.device.encode(), 1 if args.validate else 0, info, 512)
if r == -10:
    print("--validate needs VK_LAYER_KHRONOS_validation, which isn't installed.", flush=True)
    sys.exit(4)
if r == -2:
    print(f"no Vulkan device has {args.device!r} in its name.", flush=True)
    sys.exit(4)
ok(r, "init")
results["device"] = info.value.decode()
print("device:", results["device"], flush=True)
RES = OUT / "screen-gpu" / "".join(c if c.isalnum() else "-" for c in args.device.lower())
RES.mkdir(parents=True, exist_ok=True)

if args.bench:
    # the GPU kept busy (no host copies between frames) so that its clocks stay up, as under a game; the pass's own timestamps
    lib.sg_bench(1)
    bench = {}
    for w, h_ in ((1920, 1080), (2560, 1440), (3840, 2160)):
        s = Screen("R8G8B8A8_UNORM", w, h_)
        image = np.resize(test_image(64, 64), (h_, w, 3))
        data = s.pack(image)  # packed once: the host does nothing between frames
        sink = ctypes.create_string_buffer(len(data))
        drew_c = ctypes.c_int()

        def frame(now):
            ok(lib.sg_frame(data, sink, s.bpp, now, drew_c), "frame")
            return drew_c.value != 0
        lib.sg_bench(0)
        frame(0.5)  # the picture, once
        lib.sg_bench(1)
        row = {}
        for label in ("effect", "blur", "dim"):
            lib.sg_new_pass()
            lib.sg_backdrop_budget(1e6)  # timed whatever it costs: the low-end rule would step down after 31 frames
            if label == "effect":
                x = lib.sg_play(effect(exposure=0.2, contrast=1.1, saturation=0.8, tint=(0.8, 0.9, 1.0, 0.5), vignette=(0, 0, 0, 0.5)))
            else:
                ask(backdrop(fade_in=0, mode=BLUR if label == "blur" else DIM))
            t0 = time.monotonic()
            while time.monotonic() - t0 < 20 and not frame(1.0):
                pass
            gpu = []
            for i in range(300):
                if frame(1.0 + i / 60) and i >= 100:
                    gpu.append(lib.sg_gpu_us())
            lib.sg_clear()
            row[label] = dict(median_us=float(np.median(gpu)), p10_us=float(np.percentile(gpu, 10)), min_us=float(np.min(gpu)))
            print(f"bench {w}x{h_} {label}: median {np.median(gpu):.0f} us, 10th percentile {np.percentile(gpu, 10):.0f} us, min {np.min(gpu):.0f} us of GPU", flush=True)
        bench[f"{w}x{h_}"] = row
    lib.sg_bench(0)
    lib.sg_shutdown()
    (RES / "bench.json").write_text(json.dumps({"device": results["device"], "bench": bench}, indent=1))
    print(f"bench: {RES / 'bench.json'}", flush=True)
    sys.exit(0)

if args.validate:
    seen = lib.sg_validation_control()
    if seen != 3:
        print(f"the validation layer did not report what it should (saw {seen} of the control's 3). A clean run would mean nothing, so stopping.", flush=True)
        sys.exit(5)
    check(True, "validation control: the layer reports a core rule and a synchronization hazard")

# ---- the committed SPIR-V ---------------------------------------------------------------------------------------------------------------------------
tag("spirv")
check(lib.sg_effect_size() == ctypes.sizeof(Effect), "KilnScreenEffect's size is the mirror's here")
check(lib.sg_frame_size() == 16 + 96 * 8, "GpuFrame is 784 bytes")
if shutil.which("spirv-val") and shutil.which("spirv-dis"):
    for name in ("screen_vs", "screen_fs"):
        path = SHADERS / "build" / f"{name}.spv"
        check(subprocess.run(["spirv-val", "--target-env", "vulkan1.0", str(path)]).returncode == 0, f"{name}.spv passes spirv-val for Vulkan 1.0")
    dis = subprocess.run(["spirv-dis", str(SHADERS / "build" / "screen_fs.spv")], capture_output=True, text=True).stdout
    offsets = [int(x) for x in re.findall(r"OpMemberDecorate %\S+ \d+ Offset (\d+)", dis)]
    check(offsets == [0, 16, 32, 48, 64, 80, 0, 8, 12, 16], f"the constant buffer's offsets are GpuFrame's ({offsets})")
    check("ArrayStride 96" in dis, "effects are 96 bytes apart")
    check(sorted(re.findall(r"OpDecorate %\S+ Binding (\d+)", dis)) == ["0", "1"] and set(re.findall(r"OpDecorate %\S+ DescriptorSet (\d+)", dis)) == {"0"}, "set 0, bindings 0 and 1")
    check(lib.sg_backdrop_size() == ctypes.sizeof(Backdrop) == 80, "KilnScreenBackdrop's size is the mirror's here (80)")
    path = SHADERS / "build" / "backdrop_fs.spv"
    check(subprocess.run(["spirv-val", "--target-env", "vulkan1.0", str(path)]).returncode == 0, "backdrop_fs.spv passes spirv-val for Vulkan 1.0")
    dis = subprocess.run(["spirv-dis", str(path)], capture_output=True, text=True).stdout
    offsets = [int(x) for x in re.findall(r"OpMemberDecorate %\S+ \d+ Offset (\d+)", dis)]
    check(offsets == [0, 8, 16, 20, 24, 28, 32, 48, 64], f"the backdrop's push constants are chain.cpp's Push ({offsets})")
    check("PushConstant" in dis and sorted(re.findall(r"OpDecorate %\S+ Binding (\d+)", dis)) == ["0", "1"], "the backdrop: push constants, set 0 bindings 0 and 1")
if shutil.which("glslc"):
    with tempfile.TemporaryDirectory() as tmp:
        same = True
        for stage, entry, name, source in (("vertex", "vs_main", "screen_vs", "screen.hlsl"), ("fragment", "ps_main", "screen_fs", "screen.hlsl"),
                                           ("fragment", "ps_main", "backdrop_fs", "backdrop.hlsl")):
            out = Path(tmp) / f"{name}.spv"
            subprocess.run(["glslc", "--target-env=vulkan1.0", "--target-spv=spv1.0", "-O", "-x", "hlsl", f"-fshader-stage={stage}", f"-fentry-point={entry}", str(SHADERS / source), "-o", str(out)], check=True)
            same = same and out.read_bytes() == (SHADERS / "build" / f"{name}.spv").read_bytes()
        check(same, "the committed .spv files are what screen.hlsl and backdrop.hlsl compile to")

# ---- the maths, on every kind of swapchain ---------------------------------------------------------------------------------------------------------------
W, H = 64, 48
EDGE = edge_of(W, H)
CASES = {
    "exposure": [effect(exposure=1.0)],
    "exposure down": [effect(exposure=-2.0)],
    "contrast": [effect(contrast=1.4)],
    "contrast flat": [effect(contrast=0.5)],
    "saturation grey": [effect(saturation=0.0)],
    "saturation up": [effect(saturation=1.8)],
    "gamma": [effect(gamma=1.6)],
    "temperature warm": [effect(temperature=0.8)],
    "temperature cold": [effect(temperature=-1.0)],
    "tint": [effect(tint=(0.5, 0.8, 1.0, 1.0))],
    "tint half": [effect(tint=(0.5, 0.8, 1.0, 0.5))],
    "vignette": [effect(vignette=(0.0, 0.0, 0.0, 1.0), vignette_radius=0.3, vignette_softness=0.6)],
    "vignette coloured": [effect(vignette=(0.1, 0.3, 0.6, 0.7), vignette_radius=0.0, vignette_softness=1.0)],
    "fill black": [effect(fill=(0.0, 0.0, 0.0, 1.0))],
    "fill flash": [effect(fill=(1.0, 1.0, 1.0, 0.6))],
    "half strength": [effect(strength=0.5, exposure=1.0, tint=(0.2, 0.9, 0.4, 1.0), saturation=0.3)],
    "everything": [effect(exposure=0.5, contrast=1.2, saturation=0.7, gamma=1.1, temperature=-0.4, tint=(0.8, 0.9, 1.0, 0.5), vignette=(0.02, 0.05, 0.1, 0.8), vignette_radius=0.4, vignette_softness=0.5, fill=(1.0, 0.2, 0.1, 0.1))],
    "two in order": [effect(order=1, fill=(1.0, 1.0, 1.0, 0.3)), effect(order=2, tint=(1.0, 0.2, 0.2, 1.0))],
    "two the other way": [effect(order=2, fill=(1.0, 1.0, 1.0, 0.3)), effect(order=1, tint=(1.0, 0.2, 0.2, 1.0))],
    "eight at once": [effect(order=i, exposure=0.05 * i, tint=(1.0 - 0.05 * i, 1.0, 1.0, 0.5)) for i in range(8)],
}

for name in FORMATS:
    tag(f"maths {name}")
    s = Screen(name, W, H)
    image = test_image(W, H, hdr=s.fmt == FLOAT16)
    before = s.pack(image)
    # the game's picture, as the format holds it
    held, _ = s.unpack(before, W, H)
    linear = s.decode(held)

    h = lib.sg_play(effect())
    got = s.until_drawn(image)
    check(got is not None, f"{name}: the pass builds and draws, the transfer read as {status()['transfer']}")
    if s.fmt in (UNORM_BGRA, UNORM_RGBA, SRGB_BGRA, SRGB_RGBA):
        check(float(np.max(np.abs(got - held))) == 0, f"{name}: an effect that changes nothing leaves the picture exactly as it was")
    else:
        compare(s, got, linear, f"{name}: an effect that changes nothing")
    lib.sg_stop(h, 1)
    raw, drew = s.raw(image)
    check(not drew and raw == before, f"{name}: stopped, the picture is the game's, byte for byte")

    for case, effects in CASES.items():
        handles = [lib.sg_play(e) for e in effects]
        got, drew = s.frame(image)
        ordered = sorted(enumerate(effects), key=lambda x: (x[1].order, x[0]))
        want = linear
        for _, e in ordered:
            want = apply_effect(e, want, EDGE)
        check(drew, f"{name}: {case}: drew")
        compare(s, got, want, f"{name}: {case}")
        for x in handles:
            lib.sg_stop(x, 1)

    a = lib.sg_play(effect(tint=(0.2, 0.4, 0.8, 1.0)))
    got, _ = s.frame(image)
    alpha = s.unpack(s.raw(image)[0], W, H)[1]
    check(float(np.min(alpha)) == 1.0, f"{name}: alpha is kept")
    lib.sg_stop(a, 1)

# ---- the backdrop's maths, on every kind of swapchain ---------------------------------------------------------------------------------------------------------


def compare_backdrop(screen, got, want_linear, what, steps_ok=2.0):
    """The blur reads three halvings back up through two bilinear filters in RGBA16F: within two steps of the format (half floats: 0.5%)."""
    want = screen.encode(want_linear)
    if screen.fmt == FLOAT16:
        worst = float(np.max(np.abs(got - want) / np.maximum(np.abs(want), 0.02)))
        check(worst < 0.005, f"{what}: within 0.5% of the reference (worst {worst * 100:.3f}%)")
        return worst
    steps = float(np.max(np.abs(got - want) / screen.step))
    check(steps <= steps_ok, f"{what}: within {steps_ok:g} steps of the reference (worst {steps:.2f})")
    return steps


BW, BH = 64, 48
for name in FORMATS:
    tag(f"backdrop {name}")
    lib.sg_new_pass()
    for (w, h) in ((BW, BH), (67, 45)):
        s = Screen(name, w, h)
        t = shader_transfer(s.fmt, s.cs)
        image = test_image(w, h, seed=5, hdr=s.fmt == FLOAT16)
        if s.fmt == A2B10:
            image[h // 2, w // 2] = [1.0, 1.0, 1.0]   # 10000 cd/m2: the soft clip keeps it from spreading
        if s.fmt == FLOAT16:
            image[h // 2, w // 2] = [125.0, 125.0, 125.0]  # 10000 cd/m2 in scRGB
            image[h // 4, :] = SCRGB_WHITE                 # SDR white (203 cd/m2), as HDR10's 1.0
        before = s.pack(image)
        held, _ = s.unpack(before, w, h)
        linear = s.decode(held)
        size = f"{w}x{h}"
        b = backdrop(fade_in=0, fade_out=0)
        ask(b)
        got = s.until_drawn(image, 1.0)
        check(got is not None and lib.sg_drawn_mode() == BLUR, f"{name} {size}: the backdrop builds and draws blurred")
        if (w, h) == (BW, BH):
            check(exposure()["used"] == 1.0, f"{name} {size}: the first blurred frame is drawn unlevelled (nothing measured yet)")
        # the second size: a new swapchain, the same scene; the level carries on from the first (away for less than the re-seed gap)
        final = blur_values(b, linear, t, used())
        compare_backdrop(s, got, s.decode(final) if t in (1, 2) else final, f"{name} {size}: blurred and dimmed")
        if (w, h) == (BW, BH):
            # the soft clip: an HDR highlight of 10000 cd/m2 behind the menu stays under SDR white after the blur
            if s.fmt == A2B10:
                check(float(np.max(s.decode(got))) < 1.0, f"{name}: a 10000 cd/m2 highlight stays under SDR white ({float(np.max(s.decode(got))):.3f})")
            if s.fmt == FLOAT16:
                # scRGB is calmed in the same light as HDR10: SDR white at 203 cd/m2, so a highlight ends under it, and a row of SDR
                # white comes out as bright as HDR10's 1.0 would (not soft-clipped as if 80 cd/m2 were white)
                peak = float(np.max(got))
                check(peak < SCRGB_WHITE, f"{name}: a 10000 cd/m2 highlight stays under SDR white ({peak:.3f} < {SCRGB_WHITE:.3f})")
                as_80 = blur_values(b, linear, 0)  # read as if 1.0 (80 cd/m2) were white: clipped from 48 cd/m2, darker
                apart = float(np.max(np.abs(got - as_80) / np.maximum(np.abs(as_80), 0.02)))
                check(apart > 0.2, f"{name}: not read as if 80 cd/m2 were white (differs from that by up to {apart * 100:.0f}%)")
            ask(backdrop(fade_in=0, fade_out=0, mode=DIM))
            got, drew = s.frame(image, 1.1)
            check(drew and lib.sg_drawn_mode() == DIM, f"{name}: asked again for the dim only, it changes at the next frame")
            bd = backdrop(fade_in=0, fade_out=0, mode=DIM)
            compare(s, got, dim_linear(bd, linear, t=t), f"{name}: dimmed only")
            alpha = s.unpack(s.raw(image, 1.2)[0], w, h)[1]
            check(float(np.min(alpha)) == 1.0, f"{name}: the dim keeps alpha")
            # a strength under 1: the blur blended over the picture by it, in the swapchain's own values (a fade's frames are the same)
            ask(backdrop(fade_in=0, fade_out=0, strength=0.5))
            got, _ = s.frame(image, 1.3)
            # the first blurred frame's measurement came back with its image: this frame is levelled by it (seeded at once)
            e, m = exposure(), measure_ref(linear, t)
            check(e["on"] and e["seeded"] and abs(e["measured"] - m) < 0.02 and abs(e["used"] - gain_for(m)) < 0.01,
                  f"{name}: the exposure measured the frame in light ({e['measured']:.3f} log2, reference {m:.3f}) and levels by {e['used']:.3f}")
            final = blur_values(b, linear, t, used())
            sharp = held if t in (1, 2) else linear
            blend = sharp + (final - sharp) * 0.5
            compare_backdrop(s, got, s.decode(blend) if t in (1, 2) else blend, f"{name}: at strength 0.5, half over the picture")
            ask(backdrop(fade_in=0, fade_out=0, mode=DIM, strength=0.5))
            got, _ = s.frame(image, 1.4)
            compare(s, got, dim_linear(bd, linear, 0.5, t), f"{name}: dimmed at strength 0.5")
            # with an effect playing: the effect first, then the backdrop over the picture with it
            e = effect(tint=(1.0, 0.3, 0.3, 1.0), exposure=0.5)
            hfx = lib.sg_play(e)
            ask(backdrop(fade_in=0, fade_out=0))
            got, _ = s.frame(image, 1.5)
            effected, _ = s.unpack(s.pack(s.encode(apply_effect(e, linear, edge_of(w, h)))), w, h)
            fin = blur_values(b, s.decode(effected), t, used())
            compare_backdrop(s, got, s.decode(fin) if t in (1, 2) else fin, f"{name}: an effect, then the backdrop over it")
            lib.sg_stop(hfx, 1)
        let_go(1)
        raw, drew = s.raw(image, 2.0)
        check(not drew and raw == before, f"{name} {size}: let go at once, the picture is the game's, byte for byte")
    lib.sg_clear()

# ---- the backdrop's fades and its life ----------------------------------------------------------------------------------------------------------------------------
tag("backdrop envelope")
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 32, 32)
grey = np.full((32, 32, 3), 0.5)
before = s.pack(grey)
held, _ = s.unpack(before, 32, 32)
base = s.decode(held)
b = backdrop(mode=DIM, fade_in=1, fade_out=2, vignette=(0, 0, 0, 0), saturation=1)
full = dim_linear(b, base)


def level_of(got):
    return float((np.mean(base) - np.mean(s.decode(got))) / (np.mean(base) - np.mean(full)))


ask(b)
first = None
for i in range(400):
    raw, drew = s.raw(grey, 100.0)
    if drew:
        first = i
        break
    if not raw == before:
        break
    time.sleep(0.001)
check(first is None, "while the pass and the backdrop build, frames are the game's picture, byte for byte (and a fade in shows nothing at its first frame)")
got, _ = s.frame(grey, 100.5)
check(abs(level_of(got) - 0.5) < 0.02, f"half way up its fade in: half dimmed ({level_of(got):.3f})")
got, _ = s.frame(grey, 101.5)
check(abs(level_of(got) - 1) < 0.02, f"then full ({level_of(got):.3f})")
let_go(0)
got, _ = s.frame(grey, 102.5)
check(abs(level_of(got) - 0.5) < 0.02 and lib.sg_backdrop_active(), f"let go: half way down its fade out ({level_of(got):.3f})")
raw, drew = s.raw(grey, 103.6)
check(not drew and raw == before and not lib.sg_backdrop_active(), "faded out: the picture is the game's, byte for byte, and nothing is asked of the pass")
released = False
for _ in range(1000):
    if lib.sg_release():
        released = True
        break
    s.raw(grey, 104)
check(released, "nothing playing and no backdrop: the frame's copy and the blur's levels are freed, with no wait")
calls = lib.sg_pipeline_calls()
ask(backdrop(fade_in=0))
got = s.until_drawn(grey, 200.0)
check(got is not None and lib.sg_pipeline_calls() == calls and lib.sg_drawn_mode() == BLUR, "a backdrop after that builds its levels again, with the pipelines kept")
for i in range(8):
    s.raw(grey, 200.0 + i / 60)
st = bd_status()
check(st["gpu_ms"] > 0 and not st["off"] and st["blur"], f"the pass times its own frames with a backdrop ({st['gpu_ms']:.3f} ms here)")
let_go(1)
lib.sg_clear()

# ---- the blur's exposure levelling: measured on the GPU, adapting with time and not frames, clamped ----------------------------------------------------------
tag("backdrop exposure")
lib.sg_new_pass()
lib.sg_backdrop_smoothing(0.0)  # each frame its own blur: the gain is checked frame by frame (with the smoothing: "backdrop exposure and smoothing")
EW, EH = 64, 48
s = Screen("B8G8R8A8_UNORM", EW, EH, count=3)
b = backdrop(fade_in=0, fade_out=0)


def scene(scale, seed=9):
    """A picture (encoded) and its linear light as the pass reads it."""
    v = np.clip(test_image(EW, EH, seed=seed) * scale, 0, 1)
    held, _ = s.unpack(s.pack(v), EW, EH)
    return v, s.decode(held)


mid, mid_lin = scene(0.8)
dark, dark_lin = scene(0.15)
night, night_lin = scene(0.02)
snow = np.full((EH, EW, 3), 1.0)
snow_lin = s.decode(s.unpack(s.pack(snow), EW, EH)[0])
m_mid, m_dark, m_night, m_snow = (measure_ref(x, 1) for x in (mid_lin, dark_lin, night_lin, snow_lin))
check(m_night < m_dark < m_mid < m_snow, f"the scenes measure apart (log2 {m_night:.2f} < {m_dark:.2f} < {m_mid:.2f} < {m_snow:.2f})")
ask(b)
s.until_drawn(mid, 10.0)
model = ExposureModel(s.images)
model.frame(10.0, m_mid)
e = exposure()
check(e["on"] and not e["seeded"] and e["used"] == 1.0, "built with the blur; the first frame is drawn unlevelled")
# the menu stays open on the mid scene, then the scene goes dark for three seconds, at 60 fps: the GPU's level follows the model frame by frame
now, worst, worst_img, frames = 10.0, 0.0, 0.0, 0
for scene_v, scene_lin, m, seconds in ((mid, mid_lin, m_mid, 0.5), (dark, dark_lin, m_dark, 3.0)):
    for i in range(int(seconds * 60)):
        now += 1 / 60
        want = model.frame(now, m)
        got, drew = s.frame(scene_v, now)
        e = exposure()
        worst = max(worst, abs(e["used"] - want))
        frames += 1
        if i % 30 == 29:
            worst_img = max(worst_img, compare_backdrop(s, got, s.decode(blur_values(b, scene_lin, 1, want)), f"exposure at {now - 10:.2f} s: the blur levelled by {want:.3f}"))
check(worst < 0.01, f"over {frames} frames the gain each frame was drawn with is the model's (time-based, read back {s.images} frames late; worst {worst:.4f})")
check(abs(e["adapted"] - model.adapted) < 0.02 and abs(e["adapted"] - m_dark) < 0.05 * abs(m_mid - m_dark) and e["gain"] > gain_for(m_mid),
      f"after 3 s of a darker scene the level is 95% of the way there (log2 {e['adapted']:.2f}, model {model.adapted:.2f}, measured {m_dark:.2f}) and lifts it")
# night: lifted at most max_gain, so it does not turn grey; bright snow: brought down at most min_gain
for name_, v_, lin_, m_, bound in (("night", night, night_lin, m_night, EXP_MAX), ("bright snow", snow, snow_lin, m_snow, EXP_MIN)):
    for i in range(int(6 * 60)):
        now += 1 / 60
        got, _ = s.frame(v_, now)
    e = exposure()
    check(abs(e["used"] - bound) < 1e-5, f"{name_}: the gain stops at its clamp ({e['used']:.3f}, clamp {bound}; unclamped {2 ** ((np.log2(EXP_TARGET) - m_) * EXP_STRENGTH):.3f})")
    compare_backdrop(s, got, s.decode(blur_values(b, lin_, 1, bound)), f"{name_}: the blur levelled by its clamp")
# frame-rate independent: one second of the dark scene after the mid one, at 30 and at 144 fps, ends at the same level
ends = {}
for fps in (30, 144):
    let_go(1)
    s.raw(mid, now + 0.1)
    now += 10.0  # longer than the re-seed gap: the next measurement seeds again
    ask(b)
    for i in range(s.images + 1):
        s.frame(mid, now)  # seeded on the mid scene
    e = exposure()
    check(abs(e["adapted"] - e["measured"]) < 1e-6 and abs(e["measured"] - m_mid) < 0.02, f"{fps} fps: after the menu was away it seeds again at once (log2 {e['adapted']:.3f})")
    t0 = now
    for i in range(1, fps + 1):
        s.frame(dark, t0 + i / fps)
    for i in range(s.images):
        s.frame(dark, t0 + 1.0)  # the clock held: the last frames' measurements come back without moving it further
    ends[fps] = exposure()["adapted"]
ideal = m_mid + (m_dark - m_mid) * (1 - np.exp(-1.0 / EXP_TAU))
check(abs(ends[30] - ends[144]) < 0.01 and abs(ends[30] - ideal) < 0.03,
      f"after one second at 30 and at 144 fps the level is the same (log2 {ends[30]:.4f} and {ends[144]:.4f}; 1 - exp(-1 / tau) of the way: {ideal:.4f})")
# a lightning flash: a few frames of a much brighter picture move the level only a little
let_go(1)
s.raw(mid, now + 0.1)
now += 10.0
ask(b)
for i in range(s.images + 1):
    s.frame(mid, now)
before_flash = exposure()["adapted"]
for i in range(6):
    now += 1 / 60
    s.frame(snow, now)
for i in range(s.images):
    s.frame(snow, now)
moved = exposure()["adapted"] - before_flash
jump = m_snow - m_mid
check(0 < moved < 0.15 * jump, f"a 0.1 s flash {jump:.2f} stops brighter moves the level {moved:.2f} stops (1 - exp(-0.1 / tau) of the way), not all the way")
# switched off (kiln/config/screen.json "backdropExposure": false): the next frame is unlevelled and nothing is measured
lib.sg_backdrop_exposure_on(0)
n_before = exposure()["measurements"]
for i in range(s.images + 2):
    now += 1 / 60
    got, _ = s.frame(dark, now)
e = exposure()
check(not e["on"] and e["used"] == 1.0, "switched off: the blur is drawn unlevelled")
compare_backdrop(s, got, s.decode(blur_values(b, dark_lin, 1)), "switched off: the plain blur, as before")
check(e["measurements"] - n_before <= s.images, f"switched off: no frame is measured any more (only those already in flight came back: {e['measurements'] - n_before})")
lib.sg_backdrop_exposure_on(1)
for i in range(s.images + 1):
    now += 1 / 60
    got, _ = s.frame(dark, now)
e = exposure()
check(e["on"] and e["used"] != 1.0, f"switched on again: levelled again ({e['used']:.3f})")
# the dim is never levelled
ask(backdrop(fade_in=0, fade_out=0, mode=DIM))
got, drew = s.frame(dark, now + 0.01)
compare(s, got, dim_linear(backdrop(mode=DIM), dark_lin), "the dim only is not levelled")
let_go(1)
lib.sg_backdrop_smoothing(0.6)
lib.sg_clear()

# ---- a small eighth: the grid must count every source texel once, even when some grid blocks have no texels --------------------------------------------------
tag("backdrop exposure small grid")
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 24, 24)
small = np.full((24, 24, 3), 0.4)
small[:8, :8] = 0.1  # one dark texel out of the nine at an eighth: not a larger share because the grid is 16x16
held, _ = s.unpack(s.pack(small), 24, 24)
eighth = halve(halve(halve(soft_clip(s.decode(held)))))
mean = float(np.mean(np.log2(np.maximum(eighth @ np.array([0.2126, 0.7152, 0.0722]), EXP_FLOOR))))
ask(backdrop(fade_in=0, fade_out=0))
s.until_drawn(small, 10.0)
for i in range(s.images):
    s.frame(small, 10.0 + (i + 1) / 60)
e = exposure()
check(e["seeded"] and abs(e["measured"] - mean) < 0.01,
      f"a 3x3 eighth: each texel has the same weight (log2 {e['measured']:.4f}, mean {mean:.4f})")
let_go(1)
lib.sg_clear()

# ---- the levelling and the smoothing together: the gain in the look at BlurY, the smoothing blending the levelled eighth --------------------------------------
tag("backdrop exposure and smoothing")
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", EW, EH, count=3)
mid, mid_lin = scene(0.8)
dark, dark_lin = scene(0.15)
b = backdrop(fade_in=0, fade_out=0)
ask(b)
got = s.until_drawn(mid, 10.0)
check(exposure()["used"] == 1.0, "together: the first frame of a showing, unlevelled, is written over what was kept")
compare_backdrop(s, got, s.decode(blur_values(b, mid_lin, 1)), "together: that frame's own blur")
for i in range(1, s.images + 1):
    got, _ = s.frame(mid, 10.0 + i / 60)
g = exposure()["used"]
check(exposure()["seeded"] and abs(g - gain_for(measure_ref(mid_lin, 1))) < 0.01, f"together: the measurement came back and seeded the level ({g:.3f})")
compare_backdrop(s, got, s.decode(blur_values(b, mid_lin, 1, g)),
                 "together: the seeding frame is written over the kept eighth, so the levelled picture shows at once (no drift from the unlevelled one)")
dt = 1 / 60
t1 = 10.0 + (s.images + 1) / 60
got, _ = s.frame(dark, t1)
check(abs(exposure()["used"] - g) < 1e-6, "together: the darker frame's own measurement is not back yet: the same gain")
kept_v, new_v = blur_values(b, mid_lin, 1, g), blur_values(b, dark_lin, 1, g)
compare_backdrop(s, got, s.decode(new_v + (kept_v - new_v) * np.exp(-dt / 0.6)),
                 "together: a change in the scene blends into the levelled kept eighth by 1 - exp(-dt / 0.6 s)")
let_go(1)
lib.sg_clear()

# ---- the backdrop's temporal smoothing: the kept eighth (chain.cpp), blended by 1 - exp(-dt / 0.6 s) a frame ---------------------------------------------
tag("backdrop smoothing")
SMOOTH = 0.6
lib.sg_new_pass()
lib.sg_backdrop_exposure_on(0)  # unlevelled: the references here are the plain blur (with the levelling: "backdrop exposure and smoothing")
s = Screen("B8G8R8A8_UNORM", 64, 48)
calm = test_image(64, 48, seed=21) * 0.5               # the scene behind the menu
flash = np.clip(test_image(64, 48, seed=22) * 0.5 + 0.5, 0, 1)  # lightning: much brighter, other detail
b = backdrop(fade_in=0, fade_out=0)


def blurred(img, screen=s):
    """The blur's values (encoded: the levels up from the eighth hold the swapchain's encoding) for that picture."""
    held, _ = screen.unpack(screen.pack(img), screen.w, screen.h)
    return blur_values(b, screen.decode(held), 1)


f_calm, f_flash = blurred(calm), blurred(flash)


def mixed(left):
    """The flash after a time in which `left` of the calm picture is left in the kept eighth (the blend is linear in the encoded values)."""
    return s.decode(f_flash + (f_calm - f_flash) * left)


def open_on(img, now):
    """The menu opens (again) over `img`: let go at once, ask, the first frame drawn."""
    let_go(1)
    ask(b)
    got, drew = s.frame(img, now)
    return got if drew else s.until_drawn(img, now)


ask(b)
got = s.until_drawn(calm, 10.0)
compare_backdrop(s, got, s.decode(f_calm), "smoothing: the first frame of a showing is that frame's blur, nothing kept from before")
dt = 1 / 60
got, _ = s.frame(flash, 10.0 + dt)
k = 1 - np.exp(-dt / SMOOTH)
compare_backdrop(s, got, mixed(1 - k), f"smoothing: a one-frame flash in the scene comes in by 1 - exp(-dt / 0.6 s) = {k:.3f} at 60 fps, not at once")
apart = float(np.max(np.abs(got - s.encode(s.decode(f_flash))) / s.step))
check(apart > 20, f"smoothing: so that frame is far from the flash's own blur ({apart:.0f} steps)")
# frame-rate independent: 0.3 s of the flash leaves exp(-0.3 / 0.6) of the calm picture at 20, 60 and 144 fps
for fps in (20, 60, 144):
    t0 = 20.0 + fps
    got = open_on(calm, t0)
    compare_backdrop(s, got, s.decode(f_calm), f"smoothing at {fps} fps: the menu opened again starts from that frame's blur (no ghost of the last showing)")
    n = round(0.3 * fps)
    for i in range(1, n + 1):
        got, _ = s.frame(flash, t0 + i / fps)
    compare_backdrop(s, got, mixed(np.exp(-n / fps / SMOOTH)), f"smoothing at {fps} fps: 0.3 s into the flash, exp(-0.3 / 0.6) of the calm picture is left")
# a long gap (the frame rate fell to 1 fps): nearly all of the new frame
got = open_on(calm, 300.0)
got, _ = s.frame(flash, 302.0)
compare_backdrop(s, got, mixed(np.exp(-2.0 / SMOOTH)), "smoothing: after a 2 s gap only exp(-2 / 0.6) of the old picture is left")
# a frame drawn only dimmed (the mode changes) forgets the kept eighth: the blur after it is that frame's own
ask(backdrop(fade_in=0, fade_out=0, mode=DIM))
_, drew = s.frame(flash, 303.0)
check(drew and lib.sg_drawn_mode() == DIM, "smoothing: a frame drawn dimmed only")
ask(b)
got, _ = s.frame(calm, 303.0 + dt)
compare_backdrop(s, got, s.decode(f_calm), "smoothing: the blur after a dimmed frame starts again from its own frame")
# the device goes away and comes back: the levels are made again and start from the frame
got, _ = s.frame(flash, 303.1)
lib.sg_device_gone()
got = s.until_drawn(calm, 303.2)
compare_backdrop(s, got, s.decode(f_calm), "smoothing: after the device went away the first blur is that frame's own")
# another size: new levels, nothing kept
got, _ = s.frame(flash, 303.3)
s2 = Screen("B8G8R8A8_UNORM", 67, 45)
calm2 = test_image(67, 45, seed=23) * 0.5
got2 = s2.until_drawn(calm2, 303.4)
compare_backdrop(s2, got2, s2.decode(blurred(calm2, s2)), "smoothing: at a new size the first blur is that frame's own")
# switched off (kiln/config/screen.json "backdropSmoothing": false): every frame is its own blur, as before
s = Screen("B8G8R8A8_UNORM", 64, 48)
if hasattr(lib, "sg_backdrop_smoothing"):
    lib.sg_backdrop_smoothing(0.0)
got = open_on(calm, 400.0)
got, _ = s.frame(flash, 400.0 + dt)
compare_backdrop(s, got, s.decode(f_flash), "smoothing off: a flash shows in the next frame, as before")
if hasattr(lib, "sg_backdrop_smoothing"):
    lib.sg_backdrop_smoothing(SMOOTH)
got, _ = s.frame(calm, 400.0 + 2 * dt)
compare_backdrop(s, got, mixed(1 - np.exp(-dt / SMOOTH)), "smoothing on again: it blends from the last frame")
check(not status()["off"] and not bd_status()["off"] and bd_status()["blur"], "smoothing: the pass and the blur are still on")
let_go(1)
lib.sg_clear()

# ---- the backdrop on a real swapchain, and a resize -----------------------------------------------------------------------------------------------------------------
tag("backdrop swapchain")
if lib.sg_surface_formats(ctypes.create_string_buffer(4096), 4096) >= 0:
    lib.sg_new_pass()
    s = Screen(UNORM_BGRA, 128, 96, kind=1, count=3)
    image = test_image(128, 96, seed=3)
    held, _ = s.unpack(s.pack(image), 128, 96)
    b = backdrop(fade_in=0)
    ask(b)
    got = s.until_drawn(image, 1.0)
    compare_backdrop(s, got, s.decode(blur_values(b, s.decode(held), 1)), "swapchain: the backdrop, read back from a driver's swapchain image")
    for i in range(30):
        got, _ = s.frame(image, 1.0 + i / 60)
    compare_backdrop(s, got, s.decode(blur_values(b, s.decode(held), 1, used())), "swapchain: and levelled by its exposure half a second later")
    s2 = Screen(UNORM_BGRA, 200, 120, kind=1, count=3)
    image2 = test_image(200, 120, seed=4)
    held2, _ = s2.unpack(s2.pack(image2), 200, 120)
    got2 = s2.until_drawn(image2, 2.0)
    compare_backdrop(s2, got2, s2.decode(blur_values(b, s2.decode(held2), 1, used())), "swapchain: after a resize the backdrop goes on at the new size")
    let_go(1)
    lib.sg_clear()
else:
    print("SKIP the backdrop on a real swapchain: no headless presentation here", flush=True)

# ---- the low-end rule: too slow, it steps aside (Kiln dims itself, no GPU pass: kiln.screen's dim costs as much where it matters); a new ------
# ---- swapchain is measured again, also after an idle release let go of the slow one ----------------------------------------------------------
tag("backdrop low end")
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 64, 48)
image = test_image(64, 48)
before = s.pack(image)
lib.sg_backdrop_budget(0.0001)  # every GPU is too slow for this
ask(backdrop(fade_in=0))
s.until_drawn(image, 1.0)
modes = []
for i in range(200):
    raw, drew = s.raw(image, 1.0 + i / 60)
    modes.append(lib.sg_drawn_mode())
    if lib.sg_backdrop_aside():
        # the frame that found it too slow was already drawn blurred: the next one is not drawn
        s.raw(image, 5.0)
        modes.append(lib.sg_drawn_mode())
        break
seq = [m for k, m in enumerate(modes) if k == 0 or m != modes[k - 1]]
check(seq == [BLUR, 0], f"blurred, then stepped aside after a window of timed frames, never through kiln.screen's dim ({seq}, {len(modes)} frames)")
st = bd_status()
check(lib.sg_backdrop_aside() and "dim the game themselves" in st["reason"] and "blurred (budget" in log_text(), f"and it says why: {st['reason']}")
raw, drew = s.raw(image, 10.0)
check(not drew and raw == before, "stepped aside, every frame is the game's, byte for byte")
s = Screen("B8G8R8A8_UNORM", 48, 32)
lib.sg_backdrop_budget(3.0)
got = s.until_drawn(test_image(48, 32), 11.0)
check(got is not None and lib.sg_drawn_mode() == BLUR and not lib.sg_backdrop_aside(), "a new swapchain is measured again: blurred")
# stepped aside, then freed while idle (the pass lets go of the swapchain): the slow swapchain's going still forgets it
lib.sg_backdrop_budget(0.0001)
for i in range(200):
    s.raw(test_image(48, 32), 12.0 + i / 60)
    if lib.sg_backdrop_aside():
        break
released = False
for _ in range(1000):
    if lib.sg_release():
        released = True
        break
    s.raw(test_image(48, 32), 20.0)
check(released and lib.sg_backdrop_aside(), "stepped aside and freed while idle: it stays aside on that swapchain")
s = Screen("B8G8R8A8_UNORM", 40, 30)
lib.sg_backdrop_budget(3.0)
got = s.until_drawn(test_image(40, 30), 21.0)
check(got is not None and lib.sg_drawn_mode() == BLUR and not lib.sg_backdrop_aside(), "and when that swapchain goes, the next one is measured again")
let_go(1)
lib.sg_clear()

# ---- the backdrop's failures: the effects and the game's frames go on -------------------------------------------------------------------------------------------------
tag("backdrop failure levels")
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 32, 32)
image = test_image(32, 32)
held, _ = s.unpack(s.pack(image), 32, 32)
lib.sg_inject(b"vkCreateImage", OOM, 1)  # the frame's copy is made, the blur's first level is not
ask(backdrop(fade_in=0))
got = s.until_drawn(image, 1.0)
lib.sg_inject(b"vkCreateImage", 0, 0)
st = bd_status()
check(got is not None and lib.sg_drawn_mode() == DIM and not st["blur"] and not st["off"], f"no memory for the blur: the backdrop is dimmed only ({st['reason']})")
compare(s, got, dim_linear(backdrop(), s.decode(held)), "and the dim is right")
check("the blur cannot run" in log_text(), "with a log line")
let_go(1)
lib.sg_clear()

tag("backdrop failure smoothing")
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 32, 32)
calm, flash = test_image(32, 32, seed=31) * 0.5, np.clip(test_image(32, 32, seed=32) * 0.5 + 0.5, 0, 1)
lib.sg_inject(b"vkCreateImage", OOM, 6)  # the frame's copy, four blur levels and exposure grid are made, the smoothing's kept eighth is not
b = backdrop(fade_in=0)
ask(b)
got = s.until_drawn(calm, 1.0)
lib.sg_inject(b"vkCreateImage", 0, 0)
st = bd_status()
check(got is not None and lib.sg_drawn_mode() == BLUR and st["blur"] and not st["off"] and st["reason"] == "",
      f"no memory for the smoothing: the blur runs, its reason empty ({st['reason']!r})")
check("the backdrop's smoothing cannot run" in log_text(), "with a log line")
check(exposure()["on"], "a failure of only the kept eighth leaves exposure levelling available")
got, _ = s.frame(flash, 1.0 + 1 / 60)
held, _ = s.unpack(s.pack(flash), 32, 32)
compare_backdrop(s, got, s.decode(blur_values(b, s.decode(held), 1)), "and each frame is blurred on its own, as before")
let_go(1)
lib.sg_clear()

tag("backdrop no blending")
# a swapchain format the device cannot blend into (no mandatory support for A2R10G10B10): the blur shows at full weight through its fade
lib.sg_new_pass()
lib.sg_no_blend(1)
s = Screen("B8G8R8A8_UNORM", 32, 32)
image = test_image(32, 32)
held, _ = s.unpack(s.pack(image), 32, 32)
b = backdrop(fade_in=0)
ask(b)
got = s.until_drawn(image, 1.0)
compare_backdrop(s, got, s.decode(blur_values(b, s.decode(held), 1)), "no blending: the blur at full weight")
let_go(1)
ask(backdrop(fade_in=1))
raw, drew = s.raw(image, 200.0)  # its fade starts: nothing yet
got, drew = s.frame(image, 200.5)
check(drew and lib.sg_drawn_mode() == BLUR, "no blending: drawn half way through its fade")
compare_backdrop(s, got, s.decode(blur_values(b, s.decode(held), 1, used())), "no blending: half way through its fade it is the blur at full weight, not blended")
alpha = s.unpack(s.raw(image, 200.6)[0], 32, 32)[1]
check(float(np.min(alpha)) == 1.0, "no blending: alpha stays opaque")
check("cannot be blended into" in log_text(), "no blending: with a log line")
lib.sg_no_blend(0)
let_go(1)
lib.sg_clear()

tag("backdrop failure pipeline")
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 32, 32)
before = s.pack(image)
hfx = lib.sg_play(effect(exposure=1))
s.until_drawn(image, 1.0)
lib.sg_inject(b"vkCreateGraphicsPipelines", OOM, 0)  # the effects' pipeline is there; the backdrop's first one fails
ask(backdrop(fade_in=0))
t0 = time.monotonic()
while not bd_status()["off"] and time.monotonic() - t0 < 20:
    s.raw(image, 1.1)
lib.sg_inject(b"vkCreateGraphicsPipelines", 0, 0)
st = bd_status()
check(st["off"] and not status()["off"], f"a backdrop that cannot be built turns the backdrop off, not the effects: {st['reason']}")
got, drew = s.frame(image, 1.2)
compare(s, got, apply_effect(effect(exposure=1), s.decode(held), edge_of(32, 32)), "the effect plays on")
check("the backdrop is off, Kiln's menus dim the game themselves" in log_text(), "with a plain log line")
lib.sg_stop(hfx, 1)
raw, drew = s.raw(image, 1.3)
check(not drew and raw == before, "and with only the backdrop asked, every frame is the game's, byte for byte")
let_go(1)
lib.sg_clear()

# ---- the envelope, reaching the pixels ------------------------------------------------------------------------------------------------------------------------
tag("envelope")
s = Screen("B8G8R8A8_UNORM", 16, 16)
grey = np.full((16, 16, 3), 0.5)
held, _ = s.unpack(s.pack(grey), 16, 16)
base = s.decode(held)
black = effect(fill=(0, 0, 0, 1), fade_in=1, seconds=1, fade_out=1)
# the pipeline first: an effect's clock starts at the first frame the pass can draw
h = lib.sg_play(effect(exposure=0.5))
s.until_drawn(grey, 90.0)
lib.sg_stop(h, 1)


def weight(got):
    return 1 - float(np.mean(s.decode(got)) / np.mean(base))


h = lib.sg_play(black)
_, drew = s.frame(grey, 100.0)
check(not drew, "at its first frame a fade in shows nothing yet, and the pass isn't asked to draw")
got, _ = s.frame(grey, 100.5)
check(abs(weight(got) - 0.5) < 0.01, f"half way up the fade in: half black ({weight(got):.3f})")
got, _ = s.frame(grey, 101.5)
check(abs(weight(got) - 1) < 0.01, f"at full: all black ({weight(got):.3f})")
got, _ = s.frame(grey, 102.5)
check(abs(weight(got) - 0.5) < 0.01, f"half way down the fade out: half black ({weight(got):.3f})")
got, drew = s.frame(grey, 103.1)
check(not drew and not lib.sg_playing(h), "ended: the pass is not asked to draw")
h = lib.sg_play(black)
s.frame(grey, 200.0)
got, _ = s.frame(grey, 200.5)
lib.sg_stop(h, 0)
got, _ = s.frame(grey, 200.5)
check(abs(weight(got) - 0.5) < 0.01, f"a stop half way up starts down from there ({weight(got):.3f})")
got, _ = s.frame(grey, 201.0)
check(abs(weight(got) - 0.25) < 0.01, f"half way through its fade out, a quarter ({weight(got):.3f})")
lib.sg_stop(h, 1)
h = lib.sg_play(effect(fill=(0, 0, 0, 1)))
got, _ = s.frame(grey, 300.0)
check(abs(weight(got) - 1) < 0.01, "strength 1")
lib.sg_set_strength(h, 0.25)
got, _ = s.frame(grey, 300.1)
check(abs(weight(got) - 0.25) < 0.01, f"set_strength reaches the pixels ({weight(got):.3f})")
lib.sg_stop(h, 1)

# ---- a real swapchain, on a headless surface: the usage flag, images from the driver, the present ---------------------------------------------------------------
tag("swapchain")
text = ctypes.create_string_buffer(4096)
usage = lib.sg_surface_formats(text, 4096)
if usage < 0:
    # NVIDIA's driver lists the extension and doesn't present to it. The plain image list above stands in there.
    results["swapchain"] = f"this device can't present to a headless surface ({usage})"
    print(f"SKIP a real swapchain: {results['swapchain']}", flush=True)
else:
    pairs = [tuple(int(x) for x in line.split()) for line in text.value.decode().splitlines()]
    results["swapchain_formats"] = pairs
    results["swapchain_usage"] = usage
    check(usage & TRANSFER_SRC != 0, f"the surface allows TRANSFER_SRC (usage 0x{usage:x}), what the pass needs kiln.ui to add")
    fmts = [p for p in pairs if p[1] == CS_SRGB and p[0] in (UNORM_BGRA, UNORM_RGBA, SRGB_BGRA, SRGB_RGBA)]
    check(bool(fmts), f"the surface offers a format the pass reads ({pairs})")
    f = fmts[0][0]
    s = Screen(f, 128, 96, kind=1, count=3)
    print(f"swapchain: format {f}, {s.images} images", flush=True)
    image = test_image(128, 96)
    held, _ = s.unpack(s.pack(image), 128, 96)
    linear = s.decode(held)
    e = effect(tint=(0.6, 0.8, 1.0, 1.0), saturation=0.5, vignette=(0, 0, 0, 0.5))
    want = apply_effect(e, linear, edge_of(128, 96))
    h = lib.sg_play(e)
    got = s.until_drawn(image, 1.0)
    compare(s, got, want, "swapchain: the effect, read back from a driver's swapchain image")
    frames_before = status()["frames"]
    for i in range(60):
        got, drew = s.frame(image, 1.0 + i / 60)
        if not drew:
            check(False, f"swapchain: frame {i} did not draw")
    check(status()["frames"] - frames_before == 60, f"swapchain: 60 presents in a row through {s.images} images")
    compare(s, got, want, "swapchain: and it is still right")
    # the game resizes: a new swapchain, the old one passed on and destroyed
    s2 = Screen(f, 200, 120, kind=1, count=3)
    image2 = test_image(200, 120, seed=11)
    held2, _ = s2.unpack(s2.pack(image2), 200, 120)
    got2 = s2.until_drawn(image2, 3.0)
    compare(s2, got2, apply_effect(e, s2.decode(held2), edge_of(200, 120)), "swapchain: after a resize the same effect plays on, at the new size")
    check(lib.sg_playing(h) == 1 and "the swapchain changed" in log_text(), "swapchain: the change was logged, and the effect kept playing")
    calls = lib.sg_pipeline_calls()
    s3 = Screen(f, 128, 96, kind=1, count=3)
    s3.until_drawn(image, 3.5)
    check(lib.sg_pipeline_calls() == calls, "swapchain: the same format needs no new pipeline")
    other = [p for p in pairs if p[1] == CS_SRGB and p[0] in (UNORM_BGRA, UNORM_RGBA, SRGB_BGRA, SRGB_RGBA) and p[0] != f]
    if other:
        s4 = Screen(other[0][0], 128, 96, kind=1, count=3)
        got = s4.until_drawn(image, 4.0)
        check(got is not None and lib.sg_pipeline_calls() == calls + 1, f"swapchain: another format ({other[0][0]}) gets its own pipeline")
    lib.sg_stop(h, 1)

# ---- nothing playing -----------------------------------------------------------------------------------------------------------------------------------------------
tag("idle")
s = Screen("B8G8R8A8_UNORM", 32, 32)
image = test_image(32, 32)
before = s.pack(image)
h = lib.sg_play(effect(exposure=1))
s.until_drawn(image, 1.0)
lib.sg_stop(h, 1)
raw, drew = s.raw(image, 1.1)
check(not drew and raw == before, "after the last effect, the frame is the game's")
released = False
for _ in range(1000):
    if lib.sg_release():
        released = True
        break
    s.raw(image, 1.2)
check(released, "the frame's copy is freed once nothing is in flight, with no wait")
calls = lib.sg_pipeline_calls()
h = lib.sg_play(effect(exposure=1))
got = s.until_drawn(image, 2.0)
held, _ = s.unpack(before, 32, 32)
compare(s, got, apply_effect(effect(exposure=1), s.decode(held), edge_of(32, 32)), "a play after that builds again and draws")
check(lib.sg_pipeline_calls() == calls, "and the pipeline was kept")
lib.sg_stop(h, 1)

# ---- failures: the game's frame goes on every time ------------------------------------------------------------------------------------------------------------------


def failing(fn, result, what, after=0, needs_frames=0):
    tag(f"failure {what}")
    lib.sg_new_pass()
    s = Screen("B8G8R8A8_UNORM", 32, 32)
    image = test_image(32, 32)
    before = s.pack(image)
    h = lib.sg_play(effect(exposure=1))
    if needs_frames:
        s.until_drawn(image, 1.0)
        for i in range(needs_frames):
            s.raw(image, 1.0 + i / 60)
    lib.sg_inject(fn.encode(), result, after)
    t0 = time.monotonic()
    while not status()["off"] and time.monotonic() - t0 < 20:
        s.raw(image, 2.0)
    lib.sg_inject(fn.encode(), 0, 0)
    st = status()
    check(st["off"], f"{what}: the pass turns off: {st['reason']}")
    check(f"screen: off, the game carries on: {st['reason']}" in log_text(), f"{what}: with a plain log line")
    same = True
    for i in range(s.images * 2 + 1):
        raw, drew = s.raw(image, 3.0)
        same = same and raw == before and not drew
    check(same, f"{what}: every frame after it is the game's, byte for byte, and its semaphores still work")
    lib.sg_clear()


failing("vkCreateGraphicsPipelines", OOM, "a failed pipeline")
failing("vkCreateShaderModule", OOM, "a failed shader module")
failing("vkCreateImage", OOM, "no memory for the frame's copy")
failing("vkAllocateMemory", OOM, "no memory at the second allocation", after=1)
failing("vkQueueSubmit", DEVICE_LOST, "a lost device at submit", needs_frames=4)
failing("vkWaitForFences", DEVICE_LOST, "a lost device at a fence", needs_frames=4)

tag("failure stuck fence")
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 32, 32)
image = test_image(32, 32)
before = s.pack(image)
held, _ = s.unpack(before, 32, 32)
h = lib.sg_play(effect(exposure=1))
s.until_drawn(image, 1.0)
for i in range(4):
    s.raw(image, 1.1)
lib.sg_inject(b"vkWaitForFences", TIMEOUT, 0)
lib.sg_fence_waits(None)
drawn = []
game_frames = 0
n = 0
while not status()["off"] and n < 700 + s.images:
    raw, drew = s.raw(image, 2.0)
    drawn.append(drew)
    game_frames += 1 if (not drew and raw == before) else 0
    n += 1
lib.sg_inject(b"vkWaitForFences", 0, 0)
st = status()
check(drawn[:s.images] == [True] * s.images, f"a frame whose image's last frame the GPU isn't done with is drawn all the same, on the image's other frame slot "
      f"({drawn[:s.images]})")
check(game_frames == n - s.images, f"one whose image has both frame slots on the GPU is left alone: {game_frames} of the {n - s.images} after them showed the "
      "game's picture")
check(st["skipped"] > 0, f"and counted ({st['skipped']})")
check(st["off"] and n <= 601 + s.images, f"after 600 of them it turns off, with the reason: {st['reason']}")
longest = ctypes.c_uint64()
waits = lib.sg_fence_waits(longest)
check(0 < waits and longest.value <= 2_000_000, f"no present waited longer than 2 ms for the GPU ({waits} waits, the longest {longest.value / 1e6:g} ms)")
lib.sg_clear()

tag("failure gpu behind backdrop")
# Mercelin's flicker (RTX 5070 Ti, 3 images, FIFO): the GPU had not finished an image's last frame when it came round again, so that frame went out
# without the backdrop: the sharp world between blurred frames. Now it records into the image's other frame slot.
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 32, 32)
image = test_image(32, 32)
before = s.pack(image)
ask(backdrop(fade_in=0))
s.until_drawn(image, 1.0)
for i in range(4):
    s.raw(image, 1.1 + i / 60)
lib.sg_inject(b"vkWaitForFences", TIMEOUT, 0)  # every image's last frame still on the GPU, as the pass sees it
modes = []
for i in range(s.images):
    raw, drew = s.raw(image, 1.2 + i / 60)
    modes.append(lib.sg_drawn_mode() if drew and raw != before else 0)
raw, drew = s.raw(image, 1.3)
lib.sg_inject(b"vkWaitForFences", 0, 0)
check(modes == [BLUR] * s.images, f"the GPU a whole swapchain of frames behind: each image's next frame is still drawn blurred, none shows the sharp picture "
      f"({modes})")
check(not drew and raw == before and "a frame went out without the backdrop" in log_text(),
      "only with both of an image's frame slots on the GPU is a frame left alone, and kiln.log says so")
raw, drew = s.raw(image, 1.4)
check(drew and raw != before and lib.sg_drawn_mode() == BLUR and not status()["off"], "the GPU caught up: blurred again")
let_go(1)
lib.sg_clear()

tag("backdrop gpu held")
# The same with the GPU really behind, not a fence that only reads as busy: while held (sg_hold), every submission (the frames' and the pass's)
# waits on the host and reaches the queue in order only when let go, so the pass's fences are really unsignalled when their image comes round
# again. A slot used while the GPU still has it (its fence reset or its command buffer recorded again) is counted by the harness.
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 32, 32)
image = test_image(32, 32)
before = s.pack(image)
ask(backdrop(fade_in=0))
s.until_drawn(image, 1.0)
for i in range(4):
    s.raw(image, 1.1 + i / 60)


def held_frames(order, t0):
    """Presents of the images in `order` with the GPU held until after the last: whether the pass took each, its waits with a timeout
    and the longest timeout, its CPU time in ms; how many frames were counted skipped; how often a held slot was used again."""
    skipped0 = status()["skipped"]
    lib.sg_fence_waits(None)
    ok(lib.sg_hold(1), "hold the GPU")
    out = []
    for k, img in enumerate(order):
        d, longest = ctypes.c_int(), ctypes.c_uint64()
        ok(lib.sg_held_frame(img, t0 + k / 60, d), "a held frame")
        waits = lib.sg_fence_waits(longest)
        out.append(dict(drew=bool(d.value), waits=waits, longest=longest.value, ms=lib.sg_cpu_us() / 1000))
    touched = ok(lib.sg_hold(0), "let the GPU go on")
    return out, status()["skipped"] - skipped0, touched


said = log_text().count("a frame went out without the backdrop")
n2 = 2 * s.images
got, skips, touched = held_frames(list(range(s.images)) * 2 + [0], 1.2)
check([g["drew"] for g in got[:n2]] == [True] * n2 and not any(g["waits"] for g in got[:n2]),
      f"the GPU really a whole swapchain of frames behind: each image's next frame is drawn on its other frame slot, with no wait "
      f"({[g['drew'] for g in got[:n2]]})")
check(touched == 0, f"no slot the GPU still had was used again ({touched} fence resets or recordings of a held frame's)")
last = got[-1]
check(not last["drew"] and skips == 1 and last["waits"] == 1 and last["longest"] == 2_000_000,
      f"with both of an image's slots pending, the frame is left alone and counted after one wait of at most 2 ms ({skips} skipped; "
      f"{last['waits']} wait, {last['longest'] / 1e6:g} ms)")
check(last["ms"] < 50, f"that present took {last['ms']:.2f} ms, not the held GPU's time")
check(log_text().count("a frame went out without the backdrop") == said + 1, "kiln.log says so, once")
raw, drew = s.raw(image, 1.5)
check(drew and raw != before and lib.sg_drawn_mode() == BLUR and not status()["off"], "the GPU let go: blurred again, the pass on")
# images handed back out of order, as a present layer may: image 0 again two presents after its last one
got, skips, touched = held_frames([0, 1, 0, 1, 2, 0], 1.6)
drew = [g["drew"] for g in got]
check(drew == [True] * 5 + [False] and skips == 1 and touched == 0,
      f"images out of order (0 1 0 1 2 0), the GPU held: an image's first two frames drawn, the third left alone, no held slot used again "
      f"({drew}, {touched})")
check(not any(g["waits"] for g in got[:5]) and max(g["longest"] for g in got) <= 2_000_000, "no wait while a slot was free, none over 2 ms")
check(log_text().count("a frame went out without the backdrop") == said + 1, "and no second kiln.log line for the same pass")
raw, drew = s.raw(image, 1.8)
check(drew and raw != before and lib.sg_drawn_mode() == BLUR, "blurred again after")
let_go(1)
lib.sg_clear()

tag("failure unsupported")
lib.sg_new_pass()
s = Screen(FLOAT16, 16, 16, cs=CS_SRGB)
image = test_image(16, 16)
lib.sg_play(effect(exposure=1))
_, drew = s.raw(image, 1.0)
st = status()
check(st["off"] and not drew and "no reading" in st["reason"], f"a swapchain it can't interpret: {st['reason']}")
lib.sg_clear()
lib.sg_new_pass()
s = Screen("B8G8R8A8_UNORM", 16, 16, usage=COLOR_ATTACHMENT)
lib.sg_play(effect(exposure=1))
_, drew = s.raw(test_image(16, 16), 1.0)
st = status()
check(st["off"] and not drew and "can't be read" in st["reason"], f"a swapchain without TRANSFER_SRC, as when a surface refuses it: {st['reason']}")
lib.sg_clear()

# ---- what it costs --------------------------------------------------------------------------------------------------------------------------------------------------------
tag("cost")
lib.sg_new_pass()
lib.sg_backdrop_budget(1e6)  # timed whatever it costs: at 4K a weak iGPU's blur is over the 3 ms budget and would step aside before the dim is timed
for w, h_ in ((1920, 1080), (2560, 1440), (3840, 2160)):
    s = Screen("B8G8R8A8_UNORM", w, h_)
    image = np.zeros((h_, w, 3)) + 0.4
    idle = []
    for _ in range(20):
        s.raw(image, 1.0)
        idle.append(lib.sg_cpu_us())
    e = effect(exposure=0.2, contrast=1.1, saturation=0.8, tint=(0.8, 0.9, 1.0, 0.5), vignette=(0, 0, 0, 0.5))
    x = lib.sg_play(e)
    s.until_drawn(image, 1.0)
    cpu, gpu = [], []
    for i in range(40):
        _, drew = s.raw(image, 1.0 + i / 60)
        if drew:
            cpu.append(lib.sg_cpu_us())
            gpu.append(lib.sg_gpu_us())
    lib.sg_stop(x, 1)
    results["cost"][f"{w}x{h_}"] = dict(cpu_us_idle=float(np.median(idle)), cpu_us=float(np.median(cpu)), gpu_us=float(np.median(gpu)), gpu_us_min=float(np.min(gpu)))
    print(f"cost at {w}x{h_}: nothing playing {np.median(idle):.1f} us of CPU in the runner; playing {np.median(cpu):.0f} us of CPU, {np.median(gpu):.0f} us of GPU (min {np.min(gpu):.0f})", flush=True)
    for label, b in (("blur", backdrop(fade_in=0)), ("dim", backdrop(fade_in=0, mode=DIM))):
        ask(b)
        s.until_drawn(image, 2.0)
        for i in range(10):
            s.raw(image, 2.0)
        cpu, gpu = [], []
        for i in range(40):
            _, drew = s.raw(image, 2.0 + i / 60)
            if drew:
                cpu.append(lib.sg_cpu_us())
                gpu.append(lib.sg_gpu_us())
        let_go(1)
        s.raw(image, 3.0)
        results["cost"][f"{w}x{h_}"][label] = dict(cpu_us=float(np.median(cpu)), gpu_us=float(np.median(gpu)), gpu_us_min=float(np.min(gpu)), own_gpu_ms=bd_status()["gpu_ms"])
        print(f"cost at {w}x{h_}: backdrop {label}: {np.median(cpu):.0f} us of CPU, {np.median(gpu):.0f} us of GPU (min {np.min(gpu):.0f}; the pass's own timing {bd_status()['gpu_ms'] * 1000:.0f} us)", flush=True)
results["pipeline_ms"] = status()["pipeline_ms"]
print(f"pipeline: {results['pipeline_ms']:.1f} ms, on the pass's own thread", flush=True)

results["log"] = log_text().splitlines()
lib.sg_shutdown()
results["validation"] = findings()
errors = [f for f in results["validation"] if f["severity"] == "error"]
warnings = [f for f in results["validation"] if f["severity"] == "warning"]
if args.validate:
    check(not errors, f"the validation layer found no errors, synchronization included ({len(errors)} kinds)")
    for f in errors + warnings:
        print(f"  {f['severity']} x{f['count']} {f['id']} during {f['first_during']}: {f['message'][:400]}", flush=True)
(RES / "result.json").write_text(json.dumps(results, indent=1))
print(f"{len(results['checks']) - fails} passed, {fails} failed; {RES / 'result.json'}", flush=True)
sys.exit(1 if fails else 0)
