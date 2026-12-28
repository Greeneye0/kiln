# SPDX-License-Identifier: MIT
"""What relic-probe saw. BEFORE { item: { state, worlds, problem, missing } } once in each start, LOOK { places: { place: [{ item, count, in,
shown, gear, value }] } } for each look."""
from lab import seen

PROBE = "relic-probe"
REFUSED = ("chest", "gem")
WORLD = ("box", "magic", "station")


def _of(record, start, kind):
    return [x for x in seen.of(seen.records(record.log(start), PROBE), kind) if isinstance(x, dict)]


def _held(look, what=("item", "count", "in", "gear", "value")):
    return {place: sorted(" | ".join(str(s[k]) for k in what) for s in slots) for place, slots in look["places"].items()}


def before(record, start):
    """The pack's items in the server's world in the last step before the save was read: "gem", or "gem as missing"."""
    got = _of(record, start, "BEFORE")
    if len(got) != 1:
        return seen.Unseen(f"start {start} told {len(got)} times what was there")
    return sorted(n + (" as missing" if x["missing"] else "") for n, x in got[0].items() if "server" in x["worlds"])


def same_as_first(record, start):
    """Whether every place holds in each look of a start what it held at the end of the first: items, number, slot kind, gear and value."""
    j, first, looks = seen.Facts(), _of(record, 1, "LOOK"), _of(record, start, "LOOK")
    if not first or not looks:
        return seen.Unseen(f"start {start if first else 1} did not look")
    want = _held(first[-1])
    for n, look in enumerate(looks, 1):
        for place, slots in _held(look).items():
            j.same(f"start {start}, look {n}, {place}", slots, want[place])
    return j


def shown(record, start):
    """The names the refused items have in the last look of a start (the first ask for a name can come before Kiln has read it)."""
    looks = _of(record, start, "LOOK")
    if not looks:
        return seen.Unseen(f"start {start} did not look")
    return sorted({str(s["shown"]) for slots in looks[-1]["places"].values() for s in slots if s["item"] in REFUSED})


def full(record):
    """The places of the first start that hold what was put there, each with its value: all three items, the player's storage the gems."""
    looks = _of(record, 1, "LOOK")
    if not looks:
        return seen.Unseen("the first start did not look")
    return sorted(p for p, slots in looks[-1]["places"].items()
                  if sorted(s["item"] for s in slots if s["value"]) == (["gem", "plain"] if p == "extra" else ["chest", "gem", "plain"]))


def told(record, start):
    """The line about refused items in a start: how many stacks it says the world has, and how many there are. One line, or the number of them."""
    lines = [ln for ln in record.log(start).splitlines() if "of mods that are here were refused at this start" in ln]
    if len(lines) != 1:
        return f"{len(lines)} lines"
    looks = _of(record, start, "LOOK")
    there = sum(s["item"] in REFUSED for p in WORLD for s in looks[0]["places"].get(p, ())) if looks else "?"
    named = all(x in lines[0] for x in ("relic-pack:warm_chest", "relic-pack:dark_gem", "a config its like item lacks"))
    return "names both and counts right" if named and f"there are {there} stack(s)" in lines[0] else lines[0][-400:]


def refusals(record, start):
    """How many of the pack's items the server's world refused in a start."""
    return sum("not registered in the server world" in ln for ln in record.log(start).splitlines())
