# SPDX-License-Identifier: MIT
"""Named body points use the graph's animation slots and game-space joint-local metres."""
import math
import re
import warnings

from cook.gltf import GltfError

from . import skeleton
from .gltfdoc import compose, qrot
from .graphgen import SLOTS


def _number(v):
    return type(v) in (int, float) and -3.4028234663852886e38 <= v <= 3.4028234663852886e38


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
        if radial + rider_r > body_r or y < 0 or y + rider_h > body_h:
            warnings.warn(f"{where}.{field}: rider extends outside the body's collision envelope in the rest pose", stacklevel=3)


def check(body, source, where, error):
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
    slots = body.get("slots") or {}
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
        if not isinstance(offset, list) or len(offset) != 3 or not all(_number(x) for x in offset):
            raise error(f"{entry}.offset: three finite coordinates [x, y, z] in metres")
        seat = point.get("seat")
        if seat is None:
            continue
        if not isinstance(seat, dict) or set(seat) != {"radius", "height"}:
            raise error(f"{entry}.seat: a rider envelope with radius and height in metres")
        r, h = seat["radius"], seat["height"]
        if not _number(r) or not _number(h) or r <= 0 or h < 2 * r:
            raise error(f"{entry}.seat: positive radius and height at least twice the radius")
        seats.append((f"{field} ({name})", joint, offset, r, h))

    colliders = body.get("colliders")
    if seats and isinstance(colliders, list) and 1 <= len(colliders) <= 2 and (shape := _capsule(colliders[-1])):
        _seat_warnings(where, sk, seats, shape)
    return wanted
