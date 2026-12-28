# SPDX-License-Identifier: MIT
"""What unlocked-gear-probe saw. A line is LOOK { when, chests: { a: [{ slot, item, level, highest, unlocked, tag, changed }], b: … }, parked: […], events: […] }."""
from lab import seen

PROBE = "unlocked-gear-probe"


def _looks(record, start):
    return [x for x in seen.of(seen.records(record.log(start), PROBE), "LOOK") if isinstance(x, dict)]


def _placed(look):
    """tag -> where it stands, on what, and which perks are changed there."""
    return {s["tag"]: (chest, s["slot"], s["item"], tuple(s["changed"])) for chest, slots in look["chests"].items() for s in slots if s["tag"]}


def kept(record, start, first=1):
    """The values that are on the same item with the same changed perks in every look of a start as at the end of start `first`, by name."""
    was, now = _looks(record, first), _looks(record, start)
    if not was or not now:
        return seen.Unseen(f"start {start if was else first} did not look")
    want = _placed(was[-1])
    return sorted(t for t, where in want.items() if all(_placed(x).get(t) == where for x in now))


def astray(record, start, first=1):
    """The values that are on another item than at the end of start `first`."""
    was, now = _looks(record, first), _looks(record, start)
    if not was or not now:
        return seen.Unseen(f"start {start if was else first} did not look")
    want = _placed(was[-1])
    return sorted({t for x in now for t, where in _placed(x).items() if t in want and where[:3] != want[t][:3]})


def parked(record, start):
    """The values that wait for their item at the end of a start, by name."""
    now = _looks(record, start)
    return sorted(p["tag"] or "?" for p in now[-1]["parked"]) if now else seen.Unseen(f"start {start} did not look")


def told(record, start, what):
    """How many events of a start begin with these words."""
    now = _looks(record, start)
    return sum(e["what"].startswith(what) for e in now[-1]["events"]) if now else seen.Unseen(f"start {start} did not look")


def levels(record, start):
    """Each value's item and its level at the end of a start, as text."""
    now = _looks(record, start)
    if not now:
        return seen.Unseen(f"start {start} did not look")
    return sorted(f"{s['tag']} {s['level']} with {s['unlocked']}" for slots in now[-1]["chests"].values() for s in slots if s["tag"])


def all_there(record, start, first=1):
    """Whether every value of start `first` is on its item or waits at the end of a start."""
    was, now = _looks(record, first), _looks(record, start)
    if not was or not now:
        return seen.Unseen(f"start {start if was else first} did not look")
    want = _placed(was[-1])
    return sorted(t for t in [*_placed(now[-1]), *(p["tag"] or "?" for p in now[-1]["parked"])] if t in want or t == "?") == sorted(want)
