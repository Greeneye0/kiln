# SPDX-License-Identifier: MIT
"""Checks for gameplay.prompt-reach from prompt-reach-lab's SETUP and PROBE lines."""
from lab import seen


def _records(record):
    return seen.records(record.log(1), "prompt-reach-lab")


def _probes(record):
    out = {}
    for p in seen.of(_records(record), "PROBE"):
        if isinstance(p, dict) and "mode" in p and "case" in p:
            out[(p["mode"], p["case"])] = p
    return out


def reach_probes(record, mode):
    """For skin or joint: inside is picked+accepted, margin (+0.35 m) is not picked+accepted, past (+1.2 m) is not picked+refused."""
    j, probes = seen.Facts(), _probes(record)
    cases = (
        ("inside", True, True),
        ("margin", False, True),
        ("past", False, False),
    )
    for case, want_pick, want_accept in cases:
        p = probes.get((mode, case))
        if not p:
            j.fact(f"{mode}/{case} not seen", None)
            continue
        j.same(f"{mode}/{case} picked", p.get("picked", seen.MISSING), want_pick)
        j.same(f"{mode}/{case} accepted", p.get("accepted", seen.MISSING), want_accept)
    return j


def ordinary_unchanged(record):
    """An ordinary prompt without Reach picks and accepts up close, and does not pick at 2.4 m."""
    j, probes = seen.Facts(), _probes(record)
    near_p = probes.get(("ordinary", "near"))
    mid_p = probes.get(("ordinary", "mid"))
    if not near_p:
        j.fact("ordinary/near not seen", None)
    else:
        j.same("ordinary/near picked", near_p.get("picked", seen.MISSING), True)
        j.same("ordinary/near accepted", near_p.get("accepted", seen.MISSING), True)
    if not mid_p:
        j.fact("ordinary/mid not seen", None)
    else:
        j.same("ordinary/mid picked", mid_p.get("picked", seen.MISSING), False)
    return j


def setup_valid(record):
    """The creature had valid skin geometry and a live joint, and Offers.Get echoed each option set."""
    j, recs = seen.Facts(), _records(record)
    s = seen.one(j, recs, "SETUP", "SETUP")
    if isinstance(s, dict):
        j.same("skin box valid", s.get("box_valid", seen.MISSING), True)
        j.fact(f"skin extent {s.get('skin_extent')}", isinstance(s.get("skin_extent"), (int, float)) and s["skin_extent"] > 0.1)
        j.fact(f"joint name {s.get('joint_name')!r}", isinstance(s.get("joint_name"), str) and bool(s["joint_name"]))
        j.same("Offers.Get skin reach", s.get("get_skin_reach", seen.MISSING), 3.0)
        j.same("Offers.Get skin from", s.get("get_skin_from", seen.MISSING), None)
        j.same("Offers.Get joint reach", s.get("get_joint_reach", seen.MISSING), 2.8)
        j.same("Offers.Get joint from", s.get("get_joint_from", seen.MISSING), s.get("joint_name"))
        j.same("Offers.Get ordinary reach", s.get("get_ordinary_reach", seen.MISSING), None)
    return j


def distances_valid(record):
    """Every probe measured the bot at a real distance in the intended band."""
    j, probes = seen.Facts(), _probes(record)
    bands = (
        ("skin", "inside", 1.8, 2.9),       # past stock ~1.25 m collider reach, inside Reach=3.0
        ("skin", "margin", 3.05, 3.70),     # outside Reach=3.0, inside Reach+0.75=3.75
        ("skin", "past", 3.85, 5.5),        # past Reach+0.75=3.75, well inside RangeMeters=10
        ("joint", "inside", 1.75, 2.7),     # inside Reach=2.8
        ("joint", "margin", 2.85, 3.50),    # outside Reach=2.8, inside Reach+0.75=3.55
        ("joint", "past", 3.65, 5.5),       # past Reach+0.75=3.55
        ("ordinary", "near", 0.3, 1.35),    # inside stock collider reach
        ("ordinary", "mid", 2.0, 2.9),      # outside stock reach, inside RangeMeters=4
    )
    for mode, case, lo, hi in bands:
        p = probes.get((mode, case))
        if not p:
            j.fact(f"{mode}/{case} not seen", None)
            continue
        d = p.get("actual_dist")
        j.fact(f"{mode}/{case} actual_dist={d} (want {lo}..{hi})", isinstance(d, (int, float)) and lo <= d <= hi)
    return j
