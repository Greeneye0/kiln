# SPDX-License-Identifier: MIT
"""What creatures with hit shapes cost a server, measured by the lab mod step-clock.

A machine that does other work too becomes slower and faster by more than the parts cost. So two states take turns every few seconds in one world, and
each measurement is compared with the two beside it: what changes slowly falls out.
"""
import statistics
import struct

from lab import seen
from lab.play import NotDone

PROBE, CLOCK = "hit-shapes-probe", "step-clock"
MANY = 30                              # parts of the creature `many`; one of them begins switched off
CREATURES = 10
CONTENT, PART, ACK = "kiln:content", 0, 1  # managed/services/Kiln.Content/ContentSync.cs
HEAD = struct.Struct("<HIQIIHHB")      # format, state, generation, length, fields, part, parts, codec
MOST_MS = 0.5                          # what 30 parts may add to a step
QUIET_KB, SENT_KB = 0.2, 2.5           # kB a second that one thing may add when its place is not sent, and when it is (1.8 was measured at 60 steps a second)
SENT_LEAST_KB = 0.8                    # and what it adds at least when it is sent and moves, also on a slow machine
PROGRAM = "kiln_hit_shapes"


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


def told(lab, who, line, mod=PROBE):
    try:
        got = lab.do("command", who.name, line=line, mod=mod, within_s=60)
    except NotDone as exc:
        return dict(failed=str(exc))
    return next((v for k, v in got.items() if k.isupper() and k != "DONE"), {})


def turns(lab, who, states, times, seconds=5):
    """These states in turns, `times` each: [{state, set, ...the clock's line}]. A state is a line for the probe."""
    out = []
    for n in range(times):
        for state in states if n % 2 == 0 else reversed(states):  # a b b a: none is always the first
            was = told(lab, who, state)
            lab.settle(30)
            out.append(dict(told(lab, who, f"clock x {seconds}", CLOCK), state=state, set=was))
    return out


# ---- questions ----

def _good(rounds):
    return [r for r in rounds or () if r.get("steps", 0) >= 60 and r["players"] == 3 and r["apart"] < 40 and "failed" not in r["set"]]


def _more(rounds, state, value):
    """What `value` is more in this state than in the measurements of the other beside it: (median, how many, the quarter below, the quarter above)."""
    rounds = _good(rounds)
    more = []
    for i, r in enumerate(rounds):
        beside = [value(x) for x in rounds[max(i - 1, 0):i + 2] if x["state"] != state]
        if r["state"] == state and beside:
            more.append(value(r) - statistics.mean(beside))
    if len(more) < 4:
        return None
    low, middle, high = statistics.quantiles(more, n=4)
    return middle, len(more), low, high


def _ms(program):
    def value(r):
        got = r["programs"].get(program)
        return got[0] if isinstance(got, list) else 0.0
    return value


def costs(record, rounds, state, creatures):
    """What this state costs more than the other, for 30 parts: Kiln's program, the game's programs for colliders, the step, and from step to step."""
    j = seen.Facts()
    programs = sorted({k for r in _good(rounds) for k, v in r["programs"].items() if isinstance(v, list)})
    for what, value, most in [*((p, _ms(p), None) for p in programs),
                              ("all of these programs", lambda r: sum(_ms(p)(r) for p in programs), None),
                              ("the step", lambda r: r["step"] + r["lead"], MOST_MS), ("from step to step", lambda r: r["whole"], MOST_MS)]:
        got = _more(rounds, state, value)
        if got is None:
            j.fact(f"{what}: not measured", None if most else True)
            continue
        middle, n, low, high = (x / creatures if i != 1 else x for i, x in enumerate(got))
        sure = low <= most and middle <= most if most else True
        j.fact(f"{what}: {middle:+.3f} ms for {MANY} parts, half of {n} comparisons between {low:+.3f} and {high:+.3f}", None if most and low <= most < middle else sure)
    return j


def _things(r):
    """(the things on the creature, how many of them have their place sent)"""
    return (MANY, 0) if r["state"].endswith(" many") else (r["set"].get("hung", 0), r["set"].get("sending", 0))


def _sent(j, rounds, state):
    """What the server sends more to one player in this state: kB a second, or None. Tells what it found."""
    for r in _good(rounds):  # else nothing says that the player got the things at all
        got, meant = r["set"].get("sent", 0), 1 + _things(r)[0]
        if r["sent"] is None or got < meant:
            j.fact(f'{r["state"]}: the player was sent {got} things, meant {meant}', None)
            return None
    kb = None
    for i, (what, unit) in enumerate((("sent", "kB a second"), ("updates of entities", "a second"), ("looked at and not changed", "a second"))):
        got = _more(rounds, state, lambda r: r["sent"][i])
        j.fact(f"{what}: {got[0]:+.2f} {unit} for each player, half of {got[1]} comparisons between {got[2]:+.2f} and {got[3]:+.2f}" if got else f"{what}: not measured", True if got else None)
        kb = got[0] if got and i == 0 else kb
    return kb


def _on(j, rounds, state):
    """(things, of them sent) of the measurements of this state, or None when they had none or not the same."""
    found = {_things(r) for r in _good(rounds) if r["state"] == state}
    things, sending = found.pop() if len(found) == 1 else (0, 0)
    j.fact(f"{things} things on the creature, {sending} of them have their place sent", True if things >= MANY else None)
    return (things, sending) if things >= MANY else None


def sends(record, rounds, state):
    """What the server sends more for the things on the creature: hardly anything for each whose place is not sent."""
    j = seen.Facts()
    kb, on = _sent(j, rounds, state), _on(j, rounds, state)
    if kb is not None and on:
        most = (on[0] - on[1]) * QUIET_KB + on[1] * SENT_KB
        j.fact(f"that is {kb:.2f} kB a second, at most {most:.1f}", kb <= most)
    return j


def is_sent(record, rounds, state):
    """Whether this state costs what things cost whose place is sent. Else the measurement would show no difference where there is one."""
    j = seen.Facts()
    kb, on = _sent(j, rounds, state), _on(j, rounds, state)
    if kb is not None and on:
        j.fact(f"that is {kb / on[0]:.2f} kB a second for each, at least {SENT_LEAST_KB}", True if on[0] == on[1] and kb >= on[0] * SENT_LEAST_KB else None)
    return j


def kilns_program(record, *all_rounds):
    """How long Kiln's own program runs in a step, for each state that was measured."""
    j = seen.Facts()
    by = {}
    for r in (x for rounds in all_rounds for x in _good(rounds)):
        by.setdefault(r["state"], []).append(r)
    for state, rounds in by.items():
        got = [r["programs"].get(PROGRAM) for r in rounds]
        if "plain" in state:
            continue
        if not all(isinstance(g, list) for g in got):
            j.fact(f"{state}: {got[0]}", None)
            continue
        ms = statistics.median(g[0] for g in got)
        creatures = CREATURES if "every" in state or state.endswith(f" {CREATURES}") else 1
        j.fact(f"{state}: {ms:.4f} ms a step for {creatures} x {MANY} parts, the dearest of {len(got)} measurements {max(g[0] for g in got):.4f}", ms / creatures <= MOST_MS)
    return j


def went(record, rounds, least, most):
    """Whether the creature moved as its state says: metres in 60 steps."""
    j = seen.Facts()
    ways = [r["set"].get("way") for r in _good(rounds)]
    j.fact(f"metres in 60 steps: {ways}", True if ways and all(w is not None and least <= w <= most for w in ways) else None)
    return j


def measured_well(record, rounds, wanted, at_least):
    """Whether enough measurements are good, and each had the creatures and parts that its state names. wanted: "state=creatures/active parts, ..."."""
    j = seen.Facts()
    want = {k.strip(): v for k, v in (x.split("=") for x in wanted.split(","))}
    good = _good(rounds)
    for state, counts in want.items():
        mine = [r for r in good if r["state"] == state]
        j.fact(f"{state}: {len(mine)} measurements are good", True if len(mine) >= at_least else None)
        for r in mine:
            put = r["set"]
            is_ = f'{put.get("creatures", 0)}/{put.get("active", put.get("parts", 0))}'
            if is_ != counts:
                j.fact(f"{state}: {is_} creatures and active parts, meant {counts}", None)
    j.fact("the clock was counted on", True if len({r["breaks"] for r in good}) == 1 else None)
    return j
