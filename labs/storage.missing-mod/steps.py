# SPDX-License-Identifier: MIT
"""What loss-probe saw. A line is LOOK { when, chests: { mod: { known, there: [{ entity, items }] }, game: ... }, near: [...] }."""
from lab import seen

HOLDS = {"mod": {"Material_T1_Twigs": 17, "Material_T1_Charcoal": 5}, "game": {"Material_T1_Wood_Logs": 23, "Material_T1_Metal_Scraps": 3}}
LOOKS = {1: 3, 2: 3, 3: 3, 4: 3, 5: 2, 6: 3}   # start -> how often the probe looks
LOADS = {2: 1, 3: 2, 4: 1, 5: 1, 6: 1}         # start -> the start whose last save it loads
WITHOUT = (2, 5)


def _looks(record, start):
    got = [x for x in seen.of(seen.records(record.log(start), "loss-probe"), "LOOK") if isinstance(x, dict)]
    return got if len(got) == LOOKS.get(start) else []


def _state(look, which):
    there = look["chests"][which]["there"]
    return "gone" if not there else "full" if len(there) == 1 and there[0]["items"] == HOLDS[which] else "changed"


def chest(record, which, start):
    """How one start saw a chest in all its looks: "full" (there, with exactly its items), "gone" or "changed"."""
    found = sorted({_state(x, which) for x in _looks(record, start)})
    if not found:
        return seen.Unseen(f"start {start} did not look {LOOKS.get(start)} times")
    return found[0] if len(found) == 1 else " and ".join(found)


def game_chest(record):
    """Whether the game's own chest, which no mod touches, was full in every look."""
    j = seen.Facts()
    for start in LOOKS:
        got = chest(record, "game", start)
        j.fact(f"start {start}: {got}", True if got == "full" else None)
    return j


def known_as_meant(record):
    """Whether the mod's chest was unknown to the game exactly in the starts without the mod."""
    j = seen.Facts()
    for start in LOOKS:
        known = {x["chests"]["mod"]["known"] for x in _looks(record, start)}
        j.fact(f"start {start}: known {sorted(known)}", True if known == {start not in WITHOUT} else None)
    return j


def worlds_as_meant(record):
    """Whether each start loaded the last save of the start it follows."""
    j, first = seen.Facts(), seen.loaded(record.log(1))
    for start, before in LOADS.items():
        got, saves = seen.loaded(record.log(start)), seen.written(record.log(before))
        j.fact(f"start {start} loaded {got}, the last save of start {before} is {saves[-1:]}", True if got and first and saves and got == (first[0], saves[-1]) else None)
    return j
