#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Draws this test mod's images from nothing. Standard library only; the PNGs are committed.

    python3 mods/tests/endphase-client-check/make_textures.py
"""
import math
import random
import struct
import zlib
from pathlib import Path

HERE = Path(__file__).resolve().parent


def png(path, size, pixel):
    """pixel(x, y) -> (r, g, b, a), each 0 to 255; y grows downward."""
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data))
    rows = b"".join(b"\0" + b"".join(bytes(pixel(x, y)) for x in range(size)) for y in range(size))
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
                     + chunk(b"IDAT", zlib.compress(rows, 9)) + chunk(b"IEND", b""))


def splash():
    """Red blots; alpha is the order they fill in (high first), 0 never."""
    rng = random.Random(7)
    size = 256
    blots = [(rng.random() * size, rng.random() * size, rng.uniform(6, 26), rng.uniform(0.15, 1.0)) for _ in range(70)]

    def pixel(x, y):
        best = 0.0
        for cx, cy, r, first in blots:
            # the image tiles: the nearest copy of the blot
            dx = min(abs(x - cx), size - abs(x - cx))
            dy = min(abs(y - cy), size - abs(y - cy))
            d = math.hypot(dx, dy) / r
            if d < 1:
                best = max(best, first * (1 - d * d * 0.6))
        return (130, 10, 10, round(best * 255))
    return size, pixel


def grid():
    """A grid of bright lines with a second colour on every fourth, so a seam or a jump in the pattern is easy to see."""
    size = 256

    def pixel(x, y):
        major = x % 128 < 8 or y % 128 < 8
        minor = x % 32 < 4 or y % 32 < 4
        if major:
            return (255, 240, 0, 255)
        if minor:
            return (0, 220, 255, 255)
        return (0, 0, 0, 0)
    return size, pixel


def arrow():
    """An arrow to the image's top, a letter F beside it (reads mirrored if the decal is) and a blue dot in the top right corner."""
    size = 256

    def inside_triangle(x, y):
        return 24 <= y <= 110 and abs(x - 96) <= (y - 24) * 0.75

    def letter(x, y):
        x0, y0 = 170, 90
        return (x0 <= x < x0 + 18 and y0 <= y < y0 + 100) or (x0 <= x < x0 + 62 and y0 <= y < y0 + 18) or (x0 <= x < x0 + 46 and y0 + 40 <= y < y0 + 58)

    def pixel(x, y):
        if math.hypot(x - 224, y - 32) < 20:
            return (20, 80, 255, 255)
        if inside_triangle(x, y) or (78 <= x < 114 and 108 <= y < 228):
            return (255, 255, 255, 255)
        if letter(x, y):
            return (255, 220, 0, 255)
        if x < 6 or y < 6 or x >= size - 6 or y >= size - 6:
            return (255, 255, 255, 200)
        return (40, 40, 40, 110)
    return size, pixel


def ring():
    """A ring with four ticks, the top one red."""
    size = 256

    def pixel(x, y):
        dx, dy = x - 127.5, y - 127.5
        r = math.hypot(dx, dy)
        if 96 <= r <= 118:
            return (90, 255, 120, 255)
        if 60 <= r <= 96:
            if abs(dx) < 8 and dy < 0:
                return (255, 40, 40, 255)
            if abs(dx) < 8 or abs(dy) < 8:
                return (90, 255, 120, 255)
        return (0, 0, 0, 0)
    return size, pixel


if __name__ == "__main__":
    for name, draw in (("overlays/splash", splash), ("overlays/grid", grid), ("decals/arrow", arrow), ("decals/ring", ring)):
        size, pixel = draw()
        png(HERE / f"{name}.png", size, pixel)
