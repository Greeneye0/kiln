# SPDX-License-Identifier: MIT
"""The player's own game on the wire, as far as the way into a seat goes, and what the lab mod grapple-lab wrote about each catch.

A bot's game has no screen: the stand-in answers what a game that draws the way would answer, and draws nothing. So this says what the server
makes of the answers, never how it looks.
"""
import struct
import time

from lab import seen
from lab.play import NotDone

MOD = "grapple-lab"
RIDERS = "kiln:riders"
APPROACH, PICTURE = 5, 6           # managed/services/Kiln.Gameplay/RiderArrivals.cs
EASING, SEATED = 2, 3              # AttachmentArrivalState
WAY = struct.Struct("<QIIffI")     # ride, rider, body, seconds (0: over), limit, curve
DUE = {}                           # player -> [(when, the stand-in, ride)]: not in lab.kept, which is written down


def play_a_game(lab, who, eases=True):
    """This player's game is a Kiln game from now on: one that draws the way into a seat, or an older one that knows nothing of it."""
    game, due = lab.kept.setdefault("games", {}).setdefault(who.name, dict(wire=[])), []
    DUE[who.name] = due

    def heard(peer, msg, body):
        if msg != APPROACH:
            return
        ride, _, _, seconds, _, _ = WAY.unpack_from(body)
        game["wire"].append("way" if seconds else "over")
        if seconds:
            peer.send(RIDERS, PICTURE, struct.pack("<QBf", ride, EASING, 0.5))
            due.append((time.monotonic() + seconds, peer, ride))

    lab.game_of(who, RIDERS, "1", heard, props={"kiln.rides.ease": "1"} if eases else {})


def catch(lab, who, line, arrives=True):
    """One catch. The player's game says "on the way" at once, and "seated" when the time is over, or never (arrives = false).
    A catch that could not be set up is not seen, and the others go on."""
    game, due = lab.kept["games"][who.name], DUE[who.name]
    game["wire"].clear()
    due.clear()
    lab.command(who, f"gl catch {line}")

    def over():
        for one in [d for d in due if arrives and d[0] <= time.monotonic()]:
            due.remove(one)
            one[1].send(RIDERS, PICTURE, struct.pack("<QBf", one[2], SEATED, 1))
        return lab.ends(MOD)
    try:
        lab.until("the catch is not over", over, 90)
        lab.probe(MOD, 1)
    except NotDone as exc:
        return dict(failed=str(exc))
    lab.settle(20)
    return dict(ways=game["wire"].count("way"), overs=game["wire"].count("over"))


# ---- questions ----

def _ride(j, record, label):
    got = [x for x in seen.of(seen.records(record.log(1), MOD), "RIDE") if isinstance(x, dict) and x.get("case") == label]
    if len(got) != 1:
        j.fact(f"{label}: {len(got)} results where one is meant", None)
        return None
    ride = got[0]["ride"]
    if ride["first"] == "Refused":
        j.fact(f"{label}: the seat refused: {ride['first_reason']}", False)
        return None
    return ride


def _way(ride):
    return [a[1] for a in ride["arrivals"]]


def seated(record, label):
    """Whether the server seats the rider at once and the ride stands."""
    j = seen.Facts()
    if r := _ride(j, record, label):
        j.fact(f"{label}: the ride stood after {r['active_at']} s", r["active_at"] is not None and r["active_at"] < 1)
        j.fact(f"{label}: at most {r['off_seat']} m from the seat in {r['seated_steps']} steps", r["off_seat"] < 1 if r["seated_steps"] > 10 else None)
    return j


def way(record, label, *states):
    """Whether the server says of the way into the seat what the player's game told it, in this order."""
    j = seen.Facts()
    if r := _ride(j, record, label):
        told = [x for x in _way(r) if x not in ("None", "Waiting")]  # Waiting lasts until the game's first answer, which may be the same step
        j.same(f"{label}: the way into the seat", told, list(states))
    return j


def over(record, label, within=2):
    """Whether the ride ended when it was asked to, and nothing of the way or the seat was left. within: seconds; in the air a rider who gets off
    lands with the creature first (docs/kiln/services/ride-seats.md)."""
    j = seen.Facts()
    if r := _ride(j, record, label):
        j.fact(f"{label}: asked to end at {r['asked_at']} s, ended at {r['ended_at']} s ({r['last_reason']}), {r['sank']} m further down",
               r["last"] == "Ended" and r["ended_at"] is not None and r["ended_at"] - r["asked_at"] < within)
        j.same(f"{label}: the way into the seat afterwards", r["last_arrival"], "None")
        after = [x for x in seen.of(seen.records(record.log(1), MOD), "AFTER") if isinstance(x, dict) and x.get("case") == label]
        j.fact(f"{label}: afterwards {after[0] if after else 'not seen'}", after[0]["walked"] > 0.5 and after[0]["alive"] if len(after) == 1 else None)
    return j


def halfway(record, label):
    """Whether the end came while the rider was still on the way."""
    j = seen.Facts()
    if r := _ride(j, record, label):
        at = [a[1] for a in r["arrivals"] if r["asked_at"] is not None and a[0] <= r["asked_at"]]
        j.fact(f"{label}: {at[-1] if at else 'nothing'} when it was ended", True if at and at[-1] == "Easing" else None)
    return j


def in_the_air(record, *labels):
    """Whether each catch was one: the player beside the creature, away from the seat."""
    j = seen.Facts()
    got = {x["case"]: x for x in seen.of(seen.records(record.log(1), MOD), "RIDE") if isinstance(x, dict)}
    for label in labels:
        x = got.get(label)
        j.fact(f"{label}: {x and x['gap']} m from the seat", True if x and x["near"] and x["gap"] > 1 else None)
    return j
