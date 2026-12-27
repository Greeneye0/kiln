# SPDX-License-Identifier: MIT
"""Checks for creatures.far-range from far-range-lab's SETUP, PROBE and REVERT lines."""
from lab import seen


def _records(record):
    return seen.records(record.log(1), "far-range-lab")


def _probes(record):
    out = {}
    for p in seen.of(_records(record), "PROBE"):
        if isinstance(p, dict) and "phase" in p and "distance" in p:
            out[(p["phase"], p["distance"])] = p
    return out


def _relevant(entry):
    return entry.get("relevant") if isinstance(entry, dict) else seen.MISSING


def far_range_works(record):
    """farCulling:true is relevant in peer_entities at 150 m and 195 m, and not at 205 m."""
    j, probes = seen.Facts(), _probes(record)
    for dist, want in ((150, True), (195, True), (205, False)):
        p = probes.get(("enabled", dist))
        if not p:
            j.fact(f"enabled@{dist}m not seen", None)
            continue
        rel = _relevant(p.get("far"))
        if rel is seen.MISSING or rel is None:
            j.fact(f"enabled@{dist}m far.relevant not seen", None)
        else:
            j.fact(f"enabled@{dist}m far relevant={rel}, expected {want}", bool(rel) == want)
    return j


def twin_stops_near_100(record):
    """Untouched twin is not relevant at 150, 195 or 205 m."""
    j, probes = seen.Facts(), _probes(record)
    for dist in (150, 195, 205):
        p = probes.get(("enabled", dist))
        if not p:
            j.fact(f"enabled@{dist}m not seen", None)
            continue
        rel = _relevant(p.get("twin"))
        if rel is seen.MISSING or rel is None:
            j.fact(f"enabled@{dist}m twin.relevant not seen", None)
        else:
            j.fact(f"enabled@{dist}m untouched twin relevant={rel}, expected False", rel is False)
    return j


def revert_restores_cutoff(record):
    """After Reset('farCulling'), a newly spawned creature of the edited template is no longer relevant at 150 m."""
    j, recs = seen.Facts(), _records(record)
    rev = seen.one(j, recs, "REVERT", "REVERT")
    if isinstance(rev, dict):
        j.same("reset returned true", rev.get("reset_ok", seen.MISSING), True)
        j.same("farCulling after reset", rev.get("far_after", seen.MISSING), False)
    p = _probes(record).get(("reverted", 150))
    if not p:
        j.fact("reverted@150m not seen", None)
    else:
        rel = _relevant(p.get("far"))
        j.fact(f"reverted@150m far relevant={rel}, expected False", None if rel is seen.MISSING or rel is None else rel is False)
    return j


def flags_toggled(record):
    """Both base templates started with farCulling false, and the edit flipped only the far one."""
    j, recs = seen.Facts(), _records(record)
    setup = seen.one(j, recs, "SETUP", "SETUP")
    if isinstance(setup, dict):
        j.same("far original farCulling", setup.get("far_orig", seen.MISSING), False)
        j.same("twin original farCulling", setup.get("twin_orig", seen.MISSING), False)
        j.same("far after Set(true)", setup.get("far_enabled", seen.MISSING), True)
        j.same("twin stays false", setup.get("twin_enabled", seen.MISSING), False)
        j.fact("distinct templates", setup.get("far_name") != setup.get("twin_name"))
    return j


def close_replicates(record):
    """At 60 m both templates are relevant to the bot before and after the revert (peer_entities stays live)."""
    j, probes = seen.Facts(), _probes(record)
    for phase in ("enabled", "reverted"):
        p = probes.get((phase, 60))
        if not p:
            j.fact(f"{phase}@60m not seen", None)
            continue
        for who in ("far", "twin"):
            rel = _relevant(p.get(who))
            j.fact(f"{phase}@60m {who} relevant={rel}, expected True", None if rel is seen.MISSING or rel is None else rel is True)
    return j


def creatures_placed(record):
    """Every spawned creature existed in the world and stayed near its target horizontal distance."""
    j, probes = seen.Facts(), _probes(record)
    expected = [("enabled", 60), ("enabled", 150), ("enabled", 195), ("enabled", 205), ("reverted", 60), ("reverted", 150)]
    for phase, dist in expected:
        p = probes.get((phase, dist))
        if not p:
            j.fact(f"{phase}@{dist}m not seen", None)
            continue
        for who in ("far", "twin"):
            e = p.get(who)
            if not isinstance(e, dict):
                j.fact(f"{phase}@{dist}m {who} record missing", None)
                continue
            exists = e.get("exists")
            dxz = e.get("dist_xz")
            j.fact(f"{phase}@{dist}m {who} exists={exists} dist_xz={dxz}",
                   bool(exists) and isinstance(dxz, (int, float)) and abs(dxz - dist) < 4.5)
    return j
