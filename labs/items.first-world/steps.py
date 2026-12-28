# SPDX-License-Identifier: MIT
"""What wardrobe-probe saw. ENTERED { step, save, items: { chest: { state, worlds, problem }, gem: ... } } once in each start, and
LOOK { when, slots: [{ item, count, shown, gear }] } twice in each start."""
from lab import seen

PROBE, LOGS = "wardrobe-probe", "Material_T1_Wood_Logs"
OWN = ("chest", "gem")


def _of(record, start, kind):
    return [x for x in seen.of(seen.records(record.log(start), PROBE), kind) if isinstance(x, dict)]


def _looks(record, start):
    got = _of(record, start, "LOOK")
    return got if len(got) == 2 else []


def before_the_save(record, start):
    """The pack's items that the server world had while the save of a start was still to be read."""
    got = _of(record, start, "ENTERED")
    if len(got) != 1:
        return seen.Unseen(f"start {start} told {len(got)} times when the items were in")
    if got[0]["save"] != "loading":
        return [f"the save was {got[0]['save']}"]
    return sorted(n for n, x in got[0]["items"].items() if x and "server" in x["worlds"])


def own(record, start):
    """The pack's items in the chest in both looks of a start, with their number."""
    looks = _looks(record, start)
    if not looks:
        return seen.Unseen(f"start {start} did not look twice")
    held = [sorted(f"{s['item']} {s['count']}" for s in x["slots"] if s["item"] in OWN) for x in looks]
    return held[0] if held[0] == held[1] else [f"first {held[0]}, after the save {held[1]}"]


def same_gear(record, start):
    """Whether the added chest piece has the level range and perks of the item it is like."""
    j, looks = seen.Facts(), _looks(record, start)
    if not looks:
        return seen.Unseen(f"start {start} did not look twice")
    gear = {s["item"]: s["gear"] for s in looks[-1]["slots"]}
    j.same(f"start {start}: the gear", gear.get("chest", seen.MISSING), gear.get("like the chest", seen.MISSING))
    return j


def all_logs(record):
    """Whether the 23 logs of the chest were there in every look."""
    j = seen.Facts()
    for start in (1, 2, 3, 4, 5):
        looks = _looks(record, start)
        got = [sum(s["count"] for s in x["slots"] if s["item"] == LOGS) for x in looks]
        j.fact(f"start {start}: {got} logs", True if got == [23, 23] else None)
    return j
