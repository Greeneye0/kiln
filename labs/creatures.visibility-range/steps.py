# SPDX-License-Identifier: MIT
"""Reads visibility-range-lab's lines. ROW: one creature in one phase. `decided` is what the server's distance test said for Ona at the end of
the phase, `decided_ever` whether it said yes at any time in it. `listed` and `listed_ever` are the same of the list that is filled from it,
which shows a creature coming and, for a bot, never one going (mods/visibility-range-lab)."""
import statistics
import struct

from lab import seen
from lab.play import NotDone

MOD = "visibility-range-lab"
CONTENT, PART, ACK = "kiln:content", 0, 1  # managed/services/Kiln.Content/ContentSync.cs
HEAD = struct.Struct("<HIQIIHHB")          # format, state, generation, length, fields, part, parts, codec
MOST_MS = 0.5                              # what a range may add to a step of the server
LOOK_MS = 0.25                             # what a range may add that no living creature has: Kiln's look at every entity
MANY = 10000                               # entities in the server's world, from which on the cost says something


# ---- steps ----

def has_the_mod(lab, who):
    """This player's game says that it applied what the server defines, as one with the mod does. Until then the server keeps a mod's creatures from it."""
    came = {}

    def heard(game, msg, body):
        if msg != PART:
            return
        _, state, _, _, _, part, parts, _ = HEAD.unpack_from(body)
        came.setdefault(state, set()).add(part)
        if parts and len(came[state]) == parts:
            game.send(CONTENT, ACK, struct.pack("<IB", state, 0) + bytes(5))  # applied; no counts, no text

    lab.game_of(who, CONTENT, "1", heard)


def ask(lab, who, part, seconds=60):
    """One part of the lab mod. One that could not do its work says so in its FAILED line, which is a fact of its own, and the others go on."""
    try:
        lab.command(who, f"vr {part}", MOD, seconds)
    except NotDone as exc:
        return dict(failed=str(exc))
    return dict(done=part)


# ---- questions ----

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
    name = f"{phase}: {kind} at {at} m ({r.get('dist')} m)"
    if r.get("exists") is not True:
        j.fact(f"{name} is not in the world any more", None)
        return
    if r.get("decided") is None:
        j.fact(f"{name}: the game's test was seen {r.get('tests')} times for it, too few to say", None)
        return
    j.same(f"{name}: relevant to Ona{' at any time' if once else ''}", r["decided_ever" if once else "decided"], want)
    if want or once:
        j.same(f"{name}: in the server's list for Ona{' at any time' if once else ''}", r.get("listed_ever" if once else "listed", seen.MISSING), want)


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
    return j


def shared_on_a_game_body(record):
    """docs/kiln/modding/npc-blocks.md: on a body of the game the range counts for every creature of that template."""
    j = seen.Facts()
    for kind in ("borrowed", "lender"):
        _relevant(j, record, "own", kind, 200, True)
        r = _row(j, record, "own", kind, 200)
        if r:
            j.same(f"own: {kind}: its distance", r.get("metres", seen.MISSING), 300)
    return j


def untouched_beside_it(record):
    """The same creature without a range: of the mod (own-near) and of the game (game), standing beside it and walking out and in with it."""
    j = seen.Facts()
    for kind, ins, outs in (("own-near", (60, 90), (110, 150)), ("game", (90,), (110,))):
        for at in ins:
            _relevant(j, record, "own", kind, at, True)
        for at in outs:
            _relevant(j, record, "own", kind, at, False, once=True)
    for phase, at in (("in", 90), ("out", 110), ("in-again", 90)):
        _relevant(j, record, phase, "walks-far", at, True)
        for kind in ("walks-near", "walks-game"):
            _relevant(j, record, phase, kind, at, at < 100)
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


CASES = ("far", "range", "near", "empty")
ROUNDS = range(1, 13)


def _windows(j, record):
    """The rounds of the cost part, each as {case: its window}, or None and a fact without an answer."""
    cost = _all(record, "COST")
    rounds = [{c.get("case"): c for c in cost if c.get("round") == r} for r in ROUNDS]
    whole = sum(set(r) == set(CASES) for r in rounds)
    if whole != len(ROUNDS):
        j.fact(f"{whole} rounds with all four cases, meant {len(ROUNDS)}", None)
        return None
    return rounds


def _between(values):
    return f"{statistics.median(values):.3f} ms, from {min(values):.3f} to {max(values):.3f}"


def costs_little(record):
    """What Kiln adds to a step: ten far creatures with a range against ten near ones, which the game sends to the same three players by itself.
    Medians of the steps of a window; a difference is taken inside a round. What the game's own sending costs is in the words too."""
    j = seen.Facts()
    rounds = _windows(j, record)
    if rounds is None:
        return j
    entities = max(r["range"]["entities"] for r in rounds)
    for key, what in (("list", "the pass over the players, where Kiln goes through the entities"), ("step", "the whole step")):
        far, ranged, near = ([r[case][key] for r in rounds] for case in ("far", "range", "near"))
        ours, all_of_it = [b - c for b, c in zip(ranged, near)], [b - a for b, a in zip(ranged, far)]
        j.fact(f"{entities} entities: {what} takes {_between(far)} with ten far creatures nobody gets, {_between(ranged)} with a range and {_between(near)} "
               f"with ten near ones; more in a round than near ones: {_between(ours)}; than far ones: {_between(all_of_it)}", statistics.median(ours) < MOST_MS)
    ranged, near = (statistics.median(r[case]["steps_per_s"] for r in rounds) for case in ("range", "near"))
    j.fact(f"steps a second: {ranged} with a range, {near} with near ones", ranged >= 0.98 * near)
    return j


def look_costs_little(record):
    """A range on a kind of which none lives: Kiln's look at every entity, and nothing else. The ten stand near the players in both cases.
    The look runs inside the pass over the players, so that is judged; a whole step differs by more than the limit from one window to the next."""
    j = seen.Facts()
    rounds = _windows(j, record)
    if rounds is None:
        return j
    tests = statistics.median(r["empty"]["tests_per_step"] for r in rounds)
    more = {key: [r["empty"][key] - r["near"][key] for r in rounds] for key in ("list", "step", "cpu_per_step")}
    j.fact(f"the game asks its distance test {tests:.0f} times a step; with the look the pass over the players takes more: {_between(more['list'])}; "
           f"the whole step: {_between(more['step'])}; of all threads' work: {_between(more['cpu_per_step'])}", statistics.median(more["list"]) < LOOK_MS)
    return j


def cost_was_measured(record):
    """The clocks ran, in a world large enough to say something, and each case was what it is meant to be."""
    j = seen.Facts()
    for r in _windows(j, record) or []:
        for case, c in r.items():
            what = f"round {c['round']}, {case}"
            j.fact(f"{what}: {c['steps']} steps of {c['step']} ms, {c['list']} ms of it in the pass over the players, {c['entities']} entities, {c['alive']} of the ten alive",
                   c["steps"] >= 115 and 0 < c["list"] < c["step"] and c["entities"] >= MANY and c["alive"] == 10)
            j.same(f"{what}: hooked", c["hooked"], case in ("range", "empty"))
            j.same(f"{what}: who gets the ten", c["get"], ", ".join(f"{name} {0 if case == 'far' else 10}" for name in ("Ona", "Bea", "Cal")))
            j.fact(f"{what}: one of the ten walked {c['walked']} m", c["walked"] < 0.5)
            if case != "far":  # what a player once had listed stays there, as a bot's game never answers
                j.same(f"{what}: who has them listed", c["listed"], "Ona 10, Bea 10, Cal 10")
            j.fact(f"{what}: the game asked its distance test {c['tests_per_step']} times a step", c["tests_per_step"] > 0)
            if case == "range":
                j.fact(f"{what}: {c['with_range']} creatures with it, {c['hits_per_step']} hits a step", c["with_range"] >= 10 and c["hits_per_step"] > 0)
            else:
                j.fact(f"{what}: {c['with_range']} creatures with a range, {c['hits_per_step']} hits a step", c["with_range"] == 0 and c["hits_per_step"] == 0)
    return j


# Where a creature may have walked to: 100 m and 300 m let go 2 m farther out than they take in, and it must stay on its side of that.
SIDES = {90: (75, 98), 110: (103, 125), 290: (275, 298), 310: (303, 325)}


def stood_there(record):
    j, rows = seen.Facts(), _all(record, "ROW")
    j.fact("creatures were written", len(rows) > 0 or None)
    for r in rows:
        if r.get("exists") is not True:
            if r.get("kind") != "alone":
                j.fact(f"{r.get('phase')}: {r.get('kind')} at {r.get('at')} m is gone", False)
            continue
        d = r.get("dist")
        low, high = SIDES.get(r["at"], (r["at"] - 20, r["at"] + 20))
        j.fact(f"{r['phase']}: {r['kind']} for {r['at']} m stood at {d} m", isinstance(d, (int, float)) and low < d < high)
    return j


def full_distance(record):
    j = seen.Facts()
    for phase in ("before", "range", "after"):
        for at in (60, 90):
            _relevant(j, record, phase, "plain", at, True)
    return j


def going_is_seen(record):
    j = seen.Facts()
    _relevant(j, record, "moved", "plain", 150, False)
    return j
