# SPDX-License-Identifier: MIT
"""Authoring checks for a body's slot points and visual extents."""
import math
import re
import struct
import warnings

from cook.gltf import GltfError

from . import skeleton
from .gltfdoc import compose, qrot
from .graphgen import SLOTS


def _number(v):
    return type(v) in (int, float) and -3.4028234663852886e38 <= v <= 3.4028234663852886e38


def _vec3(v):
    return isinstance(v, list) and len(v) == 3 and all(_number(x) for x in v)


def check_visual_bounds(body, where, error):
    bounds = body.get("visualBounds")
    if bounds is None:
        return
    field = f"{where}.visualBounds"
    if not isinstance(bounds, dict) or set(bounds) != {"min", "max"} or not all(_vec3(v) for v in bounds.values()):
        raise error(f"{field}: min and max must each have three finite coordinates in metres")
    # Kiln.Blocks deserializes these coordinates as floats. A box that collapses there also fails cook.
    lo, hi = (struct.unpack("<3f", struct.pack("<3f", *bounds[key])) for key in ("min", "max"))
    if lo == hi or any(a > b for a, b in zip(lo, hi)):
        raise error(f"{field}: each min must be no greater than max, with positive extent on at least one axis")


def _capsule(c):
    if not isinstance(c, dict):
        return None
    shape, r, h = c.get("shape", "capsule"), c.get("radius", .5), c.get("height", 2)
    if not _number(r) or r <= 0:
        return None
    if shape == "sphere":
        return r, 2 * r
    if shape == "capsule" and _number(h) and h >= 2 * r:
        return r, h
    return None


def _seat_warnings(where, sk, seats, collider):
    body_r, body_h = collider
    pose = []
    for rest, parent in zip(sk.rest, sk.parents):
        pose.append(rest if parent == skeleton.ROOT_PARENT else compose(pose[parent], rest))
    for field, joint, offset, rider_r, rider_h in seats:
        t, q, _ = pose[sk.index[joint]]
        x, y, z = (a + b for a, b in zip(t, qrot(q, offset)))
        radial = math.hypot(x, z)
        # Distance between the upright capsules' axis segments, before their surrounding radii.
        separation = max(0, y + rider_r - (body_h - body_r), body_r - (y + rider_h - rider_r))
        if math.hypot(radial, separation) < body_r + rider_r:
            warnings.warn(f"{where}.{field}: seated rider intersects the body's movement collider in the rest pose", stacklevel=3)
        # Both end spheres must fit. The farther endpoint from the body's axis segment
        # determines containment, including on the rounded caps and on sphere colliders.
        overhang = max(0, body_r - (y + rider_r), y + rider_h - rider_r - (body_h - body_r))
        if math.hypot(radial, overhang) + rider_r > body_r:
            warnings.warn(f"{where}.{field}: rider extends outside the body's collision envelope in the rest pose", stacklevel=3)


def check_points(body, source, where, error):
    """Validate points before emitting any resources, and return named slots required by the graph."""
    points = body.get("attachmentPoints")
    if points is None:
        return {}
    at = f"{where}.attachmentPoints"
    if not isinstance(points, list) or len(points) > len(SLOTS):
        raise error(f"{at}: an array of at most 36 named points")
    if not points:
        return {}
    if source is None:
        raise error(f"{at}: named points require an authored model")
    slots = body.get("slots")
    if slots is None:
        slots = {}
    if not isinstance(slots, dict) or len(slots) > len(SLOTS):
        raise error(f"{where}.slots: at most 36 slot-to-joint mappings")
    canonical = {s.lower(): s for s in SLOTS}
    mapped = {}
    for name, joint in slots.items():
        slot = canonical.get(name.lower())
        if slot is None or not isinstance(joint, str) or not joint.strip():
            raise error(f"{where}.slots[{name}]: a known attachment slot and a nonempty joint name")
        if slot in mapped:
            raise error(f"{where}.slots[{name}]: duplicate slot {slot}")
        mapped[slot] = joint
    try:
        sk = skeleton.from_gltf(source)
    except (GltfError, skeleton.SkeletonError, OSError, ValueError) as e:
        raise error(f"{at}: cannot read the model skeleton: {e}") from e
    for slot, joint in mapped.items():
        if joint not in sk.index:
            raise error(f"{where}.slots[{slot}]: joint {joint!r} is absent from the model skeleton")

    names, wanted, seats = set(), {}, []
    for i, point in enumerate(points):
        field = f"attachmentPoints[{i}]"
        entry = f"{where}.{field}"
        if not isinstance(point, dict) or point.keys() - {"name", "slot", "offset", "seat"}:
            raise error(f"{entry}: a named point with a slot, optional offset and optional seat envelope")
        name = point.get("name")
        if not isinstance(name, str) or not re.fullmatch(r"[A-Za-z0-9_.-]{1,64}", name):
            raise error(f"{entry}.name: 1 to 64 ASCII letters, digits, periods, underscores or hyphens")
        if name in names:
            raise error(f"{entry}.name: duplicate name {name!r}")
        names.add(name)
        slot = point.get("slot")
        slot = canonical.get(slot.lower()) if isinstance(slot, str) else None
        if slot is None:
            raise error(f"{entry}.slot: a known attachment slot")
        if slot not in mapped:
            raise error(f"{entry}.slot: {slot} is not declared in slots")
        joint = mapped[slot]
        wanted[slot] = joint
        offset = point.get("offset", [0, 0, 0])
        if not _vec3(offset):
            raise error(f"{entry}.offset: three finite coordinates [x, y, z] in metres")
        seat = point.get("seat")
        if seat is None:
            continue
        if not isinstance(seat, dict) or set(seat) != {"radius", "height"}:
            raise error(f"{entry}.seat: a rider envelope with radius and height in metres")
        r, h = seat["radius"], seat["height"]
        if not _number(r) or not _number(h):
            raise error(f"{entry}.seat: positive radius and height at least twice the radius")
        rf, hf = struct.unpack("<2f", struct.pack("<2f", r, h))
        if rf <= 0 or hf < 2 * rf:
            raise error(f"{entry}.seat: positive radius and height at least twice the radius")
        seats.append((f"{field} ({name})", joint, offset, rf, hf))

    colliders = body.get("colliders")
    if seats and isinstance(colliders, list) and 1 <= len(colliders) <= 2 and (shape := _capsule(colliders[-1])):
        _seat_warnings(where, sk, seats, shape)
    return wanted
