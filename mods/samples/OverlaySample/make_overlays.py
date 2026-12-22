#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Writes the sample's overlay images into overlays/: blood splashes and mud. Procedural, so the sample carries no art of
anyone else's. Python's standard library only. The colour is what is painted; the alpha is the order it fills in
(OverlayGrowth.Spread): high alpha shows first, low alpha last, alpha 0 never.

    python3 mods/samples/OverlaySample/make_overlays.py
"""
import math
import random
import struct
import zlib
from pathlib import Path

OUT = Path(__file__).resolve().parent / "overlays"
N = 512


def write_png(path, pixels):
    def chunk(t, d):
        return struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
    rows = bytearray()
    for y in range(N):
        rows.append(0)
        rows += pixels[y * N * 4:(y + 1) * N * 4]
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", N, N, 8, 6, 0, 0, 0))
                     + chunk(b"IDAT", zlib.compress(bytes(rows), 9)) + chunk(b"IEND", b""))


def lattice(seed, cells):
    """Tileable value noise: cells x cells random values, smoothly interpolated, wrapping at N."""
    rng = random.Random(seed)
    values = [[rng.random() for _ in range(cells)] for _ in range(cells)]

    def at(x, y):
        fx, fy = x * cells / N, y * cells / N
        ix, iy = int(fx), int(fy)
        tx, ty = fx - ix, fy - iy
        tx, ty = tx * tx * (3 - 2 * tx), ty * ty * (3 - 2 * ty)
        a, b = values[iy % cells][ix % cells], values[iy % cells][(ix + 1) % cells]
        c, d = values[(iy + 1) % cells][ix % cells], values[(iy + 1) % cells][(ix + 1) % cells]
        return (a + (b - a) * tx) * (1 - ty) + (c + (d - c) * tx) * ty

    return at


def octaves(seed, cells):
    layers = [(lattice(seed + i, cells << i), 0.5 ** i) for i in range(4)]
    total = sum(w for _, w in layers)
    return lambda x, y: sum(f(x, y) * w for f, w in layers) / total


def clamp(v):
    return 0.0 if v < 0.0 else 1.0 if v > 1.0 else v


def splats():
    """Blood: round splashes with ragged edges, drips and fine spray. Alpha falls from a splash's middle outwards."""
    order = [0.0] * (N * N)
    rng = random.Random(7)
    ragged = octaves(21, 24)

    def stamp(cx, cy, radius, peak, stretch=1.0):
        r = int(radius * 1.6 * max(1.0, stretch)) + 2
        for dy in range(-r, r + 1):
            for dx in range(-r, r + 1):
                x, y = (cx + dx) % N, (cy + dy) % N  # wraps, so the image tiles
                d = math.hypot(dx, dy / stretch) / radius
                d += (ragged(x, y) - 0.5) * 0.9
                if d < 1.0:
                    a = peak * (1.0 - 0.55 * max(d, 0.0))
                    if a > order[y * N + x]:
                        order[y * N + x] = a

    for i in range(70):  # the big splashes, the first ones strongest
        cx, cy = rng.randrange(N), rng.randrange(N)
        radius = rng.uniform(9, 34)
        peak = 1.0 - 0.6 * i / 70
        stamp(cx, cy, radius, peak)
        for _ in range(rng.randrange(2, 7)):  # drops thrown off it
            angle, far = rng.uniform(0, math.tau), radius * rng.uniform(1.2, 2.4)
            stamp(int(cx + math.cos(angle) * far) % N, int(cy + math.sin(angle) * far) % N,
                  rng.uniform(2, 6), peak * 0.85)
        if rng.random() < 0.35:  # a drip
            stamp(cx, int(cy + radius) % N, radius * 0.28, peak * 0.8, stretch=3.5)
    for _ in range(900):  # fine spray, last to show
        stamp(rng.randrange(N), rng.randrange(N), rng.uniform(1, 2.5), rng.uniform(0.15, 0.45))

    shade = octaves(33, 8)
    out = bytearray(N * N * 4)
    for y in range(N):
        for x in range(N):
            i, a = y * N + x, order[y * N + x]
            v = 0.75 + 0.5 * (shade(x, y) - 0.5) - 0.2 * a  # thick blood is darker
            out[4 * i:4 * i + 4] = bytes((int(170 * clamp(v)), int(14 * clamp(v)), int(10 * clamp(v)), int(255 * clamp(a))))
    return out


def mud():
    """Mud: clumped noise. Almost everything gets covered in the end, the clumps first."""
    clumps, grain, tone = octaves(51, 6), octaves(61, 48), octaves(71, 12)
    out = bytearray(N * N * 4)
    for y in range(N):
        for x in range(N):
            i = y * N + x
            a = clamp((clumps(x, y) - 0.28) * 2.1 + (grain(x, y) - 0.5) * 0.5)
            v = 0.8 + 0.7 * (tone(x, y) - 0.5) + 0.3 * (grain(x, y) - 0.5)
            out[4 * i:4 * i + 4] = bytes((int(clamp(v * 0.36) * 255), int(clamp(v * 0.25) * 255),
                                          int(clamp(v * 0.14) * 255), int(a * 255)))
    return out


if __name__ == "__main__":
    OUT.mkdir(exist_ok=True)
    write_png(OUT / "blood.png", splats())
    write_png(OUT / "mud.png", mud())
