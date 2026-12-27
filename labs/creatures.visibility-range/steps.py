# SPDX-License-Identifier: MIT
"""Reads visibility-range-lab's lines. ROW: one creature in one phase, with `ona` (in the server's list of what is relevant to Ona at the
end of the phase) and `ona_ever` (at any time in it)."""
from lab import seen

MOD = "visibility-range-lab"


def _all(record, kind):
    return [x for x in seen.of(seen.records(record.log(1), MOD), kind) if isinstance(x, dict)]


def _named(record, kind, key):
    return {x[key]: x for x in _all(record, kind) if key in x}


def _row(j, record, phase, kind, at):
    """The one creature of this kind and distance in the phase; None and a fact without an answer when it was not written."""
    found = [r for r in _all(record, "ROW") if (r.get("phase"), r.get("kind"), r.get("at")) == (phase, kind, at)]
    if len(found) == 1:
        return found[0]
    j.fact(f"{phase}: {kind} at {at} m was written {len(found)} times, not once", None)
    return None


def _relevant(j, record, phase, kind, at, want, once=False):
    """`once`: it must not have been relevant at any time of the phase, not only at its end."""
    r = _row(j, record, phase, kind, at)
    if r is None:
        return
    if r.get("exists") is not True:
        j.fact(f"{phase}: {kind} at {at} m is not in the world any more", None)
        return
    got = r.get("ona_ever" if once else "ona", seen.MISSING)
    j.same(f"{phase}: {kind} at {at} m ({r.get('dist')} m) relevant to Ona", got, want)


def registry_round_trip(record):
    j, by = seen.Facts(), _named(record, "REGISTRY", "when")
    for when, metres in (("before", 0), ("300", 300), ("123.5", 123.5), ("0", 0), ("reverted", 0)):
        r = by.get(when)
        if r is None:
            j.fact(f"{when}: not written", None)
            continue
        if when not in ("before", "reverted"):
            j.same(f"{when}: outcome", r.get("outcome", seen.MISSING), "Applied")
        for place in ("registry", "template", "entity_custom"):
            j.same(f"{when}: {place}", r.get(place, seen.MISSING), metres)
        j.same(f"{when}: the creature's distance", r.get("entity", seen.MISSING), metres or 100)
        j.same(f"{when}: what decides it", r.get("source", seen.MISSING), "Custom" if metres else "Normal")
        j.same(f"{when}: hooked", r.get("hooked", seen.MISSING), metres > 0)
        j.same(f"{when}: faults", r.get("faults", seen.MISSING), 0)
    return j


def reaches_300(record):
    j = seen.Facts()
    for at in (60, 150, 250, 290):
        _relevant(j, record, "range", "ranged", at, True)
    _relevant(j, record, "range", "ranged", 310, False, once=True)
    for at in (250, 290):
        r = _row(j, record, "range", "alone", at)
        if r is None:
            continue
        if r.get("exists") is True:
            _relevant(j, record, "range", "alone", at, True)
        else:  # npc-blocks.md: the range keeps no creature alive where the area is unloaded
            j.fact(f"range: the creature with no player near it at {at} m was taken away by the game", True)
    return j


def game_rule_before_and_after(record):
    j = seen.Facts()
    for at in (60, 90):
        _relevant(j, record, "before", "ranged", at, True)
        _relevant(j, record, "after", "ranged", at, True)
    _relevant(j, record, "before", "ranged", 150, False, once=True)
    for at in (150, 250, 290):
        _relevant(j, record, "after", "ranged", at, False)
    _relevant(j, record, "after", "new", 150, False, once=True)
    return j


def plain_stays_at_100(record):
    j = seen.Facts()
    for phase in ("before", "range", "after"):
        for at in (110, 150):
            _relevant(j, record, phase, "plain", at, False, once=True)
    return j


def hooks_come_and_go(record):
    j, by = seen.Facts(), _named(record, "STATUS", "when")
    for when, hooked, templates in (("before", False, 0), ("range", True, None), ("after", False, None)):
        s = by.get(when)
        if s is None:
            j.fact(f"{when}: no status", None)
            continue
        j.same(f"{when}: available", s.get("available", seen.MISSING), True)
        j.same(f"{when}: hooked", s.get("hooked", seen.MISSING), hooked)
        j.same(f"{when}: faults", s.get("faults", seen.MISSING), 0)
    start, end = by.get("range-begins"), by.get("range")
    if start and end and "hits" in start and "hits" in end:
        j.fact(f"range: hits went from {start['hits']} to {end['hits']}", end["hits"] > start["hits"])
        j.fact(f"range: passes over the players went from {start['scans']} to {end['scans']}", end["scans"] > start["scans"])
    else:
        j.fact("range: no hits written", None)
    return j


def own_creature(record):
    j = seen.Facts()
    own = seen.one(j, seen.records(record.log(1), MOD), "OWN", "the mod's creatures")
    if isinstance(own, dict):
        j.same("the template with visibilityRange", own.get("far_metres", seen.MISSING), 300)
        j.same("the template without", own.get("near_metres", seen.MISSING), 0)
    for at in (60, 150, 250, 290):
        _relevant(j, record, "own", "own-far", at, True)
    _relevant(j, record, "own", "own-far", 310, False, once=True)
    _relevant(j, record, "own", "own-near", 60, True)
    _relevant(j, record, "own", "own-near", 150, False, once=True)
    return j


def reload_with_creatures_alive(record):
    j, did, by = seen.Facts(), _named(record, "RELOAD", "phase"), _named(record, "STATUS", "when")
    for phase, there in (("loaded", True), ("unloaded", False), ("back", True), ("reloaded", True)):
        d, s = did.get(phase), by.get(phase)
        if d is None or s is None:
            j.fact(f"{phase}: not written", None)
            continue
        j.same(f"{phase}: worked ({d.get('message')})", d.get("ok", seen.MISSING), True)
        j.same(f"{phase}: the mod is loaded", d.get("loaded", seen.MISSING), there)
        j.same(f"{phase}: hooked", s.get("hooked", seen.MISSING), there)
        j.same(f"{phase}: the template's range", s.get("template_metres", seen.MISSING), 300 if there else 0)
        j.same(f"{phase}: faults", s.get("faults", seen.MISSING), 0)
        _relevant(j, record, phase, "own-far", 150, there)
        _relevant(j, record, phase, "own-near", 60, True)
    return j


def keeps_its_pace(record):
    """Off and on in turn, three rounds. The numbers are in the COST lines; here only that ten creatures do not slow the server down."""
    j, cost = seen.Facts(), _all(record, "COST")
    off = [c for c in cost if c.get("metres") == 0]
    on = [c for c in cost if c.get("metres") == 300]
    if len(off) != 3 or len(on) != 3:
        j.fact(f"{len(off)} windows without and {len(on)} with a range, not three each", None)
        return j
    for c in off:
        j.same(f"round {c['round']}, no range: creatures relevant to a player", c["pairs"], 0)
        j.same(f"round {c['round']}, no range: hooked", c["hooked"], False)
    for c in on:
        j.same(f"round {c['round']}, 300 m: creatures relevant to a player", c["pairs"], 30)
        j.fact(f"round {c['round']}, 300 m: {c['hits_per_step']} hits a step", c["hits_per_step"] > 0)
    slow, fast = min(c["steps_per_s"] for c in on), max(c["steps_per_s"] for c in off)
    j.fact(f"{slow} steps/s at worst with the range, {fast} at best without", slow >= 0.95 * fast)
    return j


def stood_there(record):
    j, rows = seen.Facts(), _all(record, "ROW")
    j.fact("creatures were written", len(rows) > 0 or None)
    for r in rows:
        if r.get("exists") is not True:
            if r.get("kind") != "alone":
                j.fact(f"{r.get('phase')}: {r.get('kind')} at {r.get('at')} m is gone", False)
            continue
        d = r.get("dist")
        # 290 must stay under 298 and 310 over 302, where the range of 300 lets go and takes in
        j.fact(f"{r['phase']}: {r['kind']} for {r['at']} m stood at {d} m", isinstance(d, (int, float)) and abs(d - r["at"]) < 6)
    return j


def full_distance(record):
    j = seen.Facts()
    for phase in ("before", "range", "after"):
        for at in (60, 90):
            _relevant(j, record, phase, "plain", at, True)
    return j


def leaving_is_seen(record):
    j = seen.Facts()
    _relevant(j, record, "moved", "plain", 150, False)
    return j
