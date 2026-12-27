# SPDX-License-Identifier: MIT
"""Our own mods as players have them, a player who plays beside them, and what became of a mod's requests to a villager."""
from lab import seen
from lab.expect import NotSeen

SOON_S = 3.0  # a request may be about to begin this long without a word


def brought(lab):
    """The ids of the mods that came with --also own-mods."""
    return sorted(lab.bench.brought())


def plays(lab, player, at, rounds, asks, line, mod):
    """One player has a mod ask a villager; until that is answered, and at least so many rounds, the other strikes, runs, jumps and turns."""
    since = lab.mark_here()
    lab.do("command", asks, line=line)
    me, n = lab.players[player], 0
    home = me.bot.position()
    while n < rounds or n < 5 * rounds and not lab.ends(mod, since):
        n += 1
        lab.do("swing", player, at=at, times=2)
        lab.came("swing.done", where=f"bot == {me.bot.id}", count=2, within_s=10)
        lab.do("drive", player, x=(-1, 1)[n % 2], y=-1, sprint=True, jump=n % 3 == 0)
        lab.settle(45)
        lab.do("drive", player)
        lab.do("move", player, to=home)  # the doll is within reach again
        lab.settle(15)
    lab.probe(mod, 60, since=since)
    return {"rounds": n}


def are_loaded(record, mods):
    """Each of these mods is in Kiln's own list of what it loaded."""
    there, j = record.health["starts"][0].get("mods"), seen.Facts()
    if there is None:
        raise NotSeen("Kiln did not tell which mods it loaded")
    for m in mods:
        j.fact(f"{m} is not loaded", m in there)
    return j


def answered(record):
    """Each request to the villager was carried out, or said while it waited what it waited for."""
    asked = seen.of(seen.records(record.log(1), "gate-villager"), "ASKED")
    if not asked:
        raise NotSeen("the villager was not asked")
    j = seen.Facts()
    for a in asked:
        what = f"request {a['n']}"
        if a["refused"]:
            j.fact(f"{what} was refused: {a['refused']}", False)
            continue
        busy = f"the villager was busy with another action, {a['busy_with']}" if a["busy_with"] else "the villager had no other action"
        if a["busy"] and a["waited_s"] <= SOON_S:
            j.fact(f"{what} came in the middle of another action and waited only {a['waited_s']:g} s", None)
        j.fact(f"{what} waited {a['silent_s']:g} s and gave no reason ({busy})", a["silent_s"] <= SOON_S)
        j.fact(f"{what} ended as {a['end']} after {a['waited_s']:g} s" + (f": {a['reason']}" if a["reason"] else ""), a["end"] == "Completed" or a["end"] == "Waiting" and bool(a["reason"]))
    return j
