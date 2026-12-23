# SPDX-License-Identifier: MIT
"""Geometry helpers: normals, tangents, bounds, handedness conversion."""
import math


def _sub(a, b):
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def _cross(a, b):
    return (a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0])


def _dot(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def _norm(v, fallback=(0.0, 1.0, 0.0)):
    ln = math.sqrt(_dot(v, v))
    return (v[0] / ln, v[1] / ln, v[2] / ln) if ln > 1e-12 else fallback


def compute_normals(P, I):
    """Area-weighted vertex normals for counter-clockwise (right-handed, glTF) triangles."""
    acc = [[0.0, 0.0, 0.0] for _ in P]
    for a, b, c in zip(I[0::3], I[1::3], I[2::3]):
        ax, ay, az = P[a][:3]
        ux, uy, uz = P[b][0] - ax, P[b][1] - ay, P[b][2] - az
        vx, vy, vz = P[c][0] - ax, P[c][1] - ay, P[c][2] - az
        fx, fy, fz = uy * vz - uz * vy, uz * vx - ux * vz, ux * vy - uy * vx
        for i in (a, b, c):
            v = acc[i]
            v[0] += fx
            v[1] += fy
            v[2] += fz
    return [_norm(tuple(v)) for v in acc]


def compute_tangents(P, N, UV, I):
    """Per-vertex tangents (xyz + handedness w) from UV derivatives, Gram-Schmidt against the normal (glTF space)."""
    tan = [[0.0, 0.0, 0.0] for _ in P]
    bit = [[0.0, 0.0, 0.0] for _ in P]
    for a, b, c in zip(I[0::3], I[1::3], I[2::3]):  # written out: every operation as ever, so every bit is
        pa, pb, pc = P[a], P[b], P[c]
        ax, ay, az = pa[0], pa[1], pa[2]
        e1x, e1y, e1z = pb[0] - ax, pb[1] - ay, pb[2] - az
        e2x, e2y, e2z = pc[0] - ax, pc[1] - ay, pc[2] - az
        ua, ub, uc = UV[a], UV[b], UV[c]
        du1, dv1 = ub[0] - ua[0], ub[1] - ua[1]
        du2, dv2 = uc[0] - ua[0], uc[1] - ua[1]
        r = du1 * dv2 - du2 * dv1
        if abs(r) < 1e-20:
            continue
        r = 1.0 / r
        sx, sy, sz = (e1x * dv2 - e2x * dv1) * r, (e1y * dv2 - e2y * dv1) * r, (e1z * dv2 - e2z * dv1) * r
        tx, ty, tz = (e2x * du1 - e1x * du2) * r, (e2y * du1 - e1y * du2) * r, (e2z * du1 - e1z * du2) * r
        for i in (a, b, c):
            s = tan[i]
            s[0] += sx
            s[1] += sy
            s[2] += sz
            t = bit[i]
            t[0] += tx
            t[1] += ty
            t[2] += tz
    out = []
    for i, n in enumerate(N):
        nx, ny, nz = n[0], n[1], n[2]
        x, y, z = tan[i]
        d = nx * x + ny * y + nz * z
        x, y, z = x - nx * d, y - ny * d, z - nz * d
        if x * x + y * y + z * z < 1e-20:  # no UV gradient: any vector perpendicular to n
            x, y, z = _cross(n, (0.0, 0.0, 1.0) if abs(nz) < 0.9 else (1.0, 0.0, 0.0))
        ln = math.sqrt(x * x + y * y + z * z)
        x, y, z = (x / ln, y / ln, z / ln) if ln > 1e-12 else (1.0, 0.0, 0.0)
        b = bit[i]
        w = -1.0 if (ny * z - nz * y) * b[0] + (nz * x - nx * z) * b[1] + (nx * y - ny * x) * b[2] < 0 else 1.0
        out.append((x, y, z, w))
    return out


def bounds(P):
    xs, ys, zs = [p[0] for p in P], [p[1] for p in P], [p[2] for p in P]
    return (min(xs), min(ys), min(zs)), (max(xs), max(ys), max(zs))


def bounding_sphere(P):
    """Centre of the box, radius to the farthest vertex (conservative)."""
    mn, mx = bounds(P)
    c = tuple((mn[i] + mx[i]) / 2 for i in range(3))
    cx, cy, cz = c
    r = max([math.sqrt((p[0] - cx) * (p[0] - cx) + (p[1] - cy) * (p[1] - cy) + (p[2] - cz) * (p[2] - cz)) for p in P])
    return c, r


def to_game(prim):
    """glTF right-handed -> game left-handed: x -> -x, tangent w -> -w; triangle order unchanged
    (the inverse of tools/kfc mesh.to_rh)."""
    out = dict(prim)
    out["positions"] = [(-p[0], p[1], p[2]) for p in prim["positions"]]
    out["normals"] = [(-n[0], n[1], n[2]) for n in prim["normals"]]
    out["tangents"] = [(-t[0], t[1], t[2], -t[3]) for t in prim["tangents"]]
    out["morphs"] = {k: [(-v[0], v[1], v[2]) for v in deltas] for k, deltas in (prim.get("morphs") or {}).items()}
    return out
