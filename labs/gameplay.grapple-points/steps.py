# SPDX-License-Identifier: MIT
"""The player's own game on the wire, as far as grapple points go, and what the lab mod grapple-lab wrote about each pull.

A bot's game has no screen: the stand-in only listens. So nothing here speaks about a rope, a camera or a
picture. The server's half is the game's own: the button, the hook, its pull and the movement.
"""
import json
import os
import struct

from lab import seen
from lab.play import NotDone

MOD = "grapple-lab"
POINTS = "kiln:grapple-points"
POINT, NEWS = 1, 2                    # managed/services/Kiln.Gameplay/AnchorSync.cs
FRAME = struct.Struct("<IQQII3d3fq")  # player, number, point (0: over), page, body, place, velocity, time
# docs/kiln/services/blast-and-grapple.md, "How fast a body can be": seconds and metres from the throw to the arrival
GUIDE = {"coming": (2.5, 45), "crossing": (3.4, 75), "leaving": (4.2, 100)}


def play_a_game(lab, who):
    """This player's game is a Kiln game from now on that hears of points and of who is on a line."""
    wire = lab.kept.setdefault("wire", {}).setdefault(who.name, [])

    def heard(game, msg, body):
        if msg == POINT:
            wire.append("point" if FRAME.unpack_from(body)[2] else "over")
        elif msg == NEWS:
            wire.append("line" if body[4] & 1 else "line_over")

    lab.game_of(who, POINTS, "1", heard)


def case(lab, who, line, within_s=170):
    """One case of the lab mod, with what the player's game heard meanwhile. One that could not be set up is not seen, and the others go on."""
    wire = lab.kept["wire"][who.name]
    before = len(wire)
    try:
        got = lab.command(who, f"gl {line}", MOD, within_s)
    except NotDone as exc:
        return dict(failed=str(exc))
    lab.settle(20)
    return dict({k: v for k, v in got.items() if k.isupper()}, wire=_heard(wire[before:]))


def moved(lab, who):
    """The player is teleported while a point is offered, and throws after that. `offered`: how often their game had heard of the point before."""
    wire = lab.kept["wire"][who.name]
    before = len(wire)
    lab.command(who, "gl moved")
    try:
        lab.wait(line="grapple-lab: LOOKS", within_s=60)
        offered = wire[before:].count("point")
        lab.probe(MOD, 120)
    except NotDone as exc:
        return dict(failed=str(exc))
    lab.settle(20)
    return dict(offered=offered)


def cut_off(lab, who):
    """The player's connection is lost in the middle of a pull."""
    lab.command(who, "gl drop")
    try:
        lab.wait(line='CHANGE {"case":"drop","kind":"Held"}', within_s=90)
        lab.leave(who, True)
        lab.probe(MOD, 60)
    except NotDone as exc:
        return dict(failed=str(exc))
    return {}


def reload_mod(lab, who):
    """The mod that owns the point is loaded again in the middle of a pull, as `reload` in Kiln's console does."""
    wire = lab.kept["wire"][who.name]
    lab.command(who, "gl reload")
    try:
        lab.wait(line='CHANGE {"case":"reload","kind":"Held"}', within_s=90)
    except NotDone as exc:
        return dict(failed=str(exc))
    before, folder = len(wire), lab.bench.folder / "kiln/control"
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "grapple.new").write_text(f"reload {MOD}\n", encoding="utf-8")
    os.replace(folder / "grapple.new", folder / "grapple.cmd")
    answer = folder / "grapple.result.json"
    lab.until("Kiln did not answer the reload", answer.is_file, 30)
    lab.settle(60)
    return dict(answer=json.loads(answer.read_text(encoding="utf-8")), wire=_heard(wire[before:]))


def _heard(kinds):
    return dict({k: kinds.count(k) for k in ("point", "over", "line", "line_over")},
                last_point=next((k for k in reversed(kinds) if k in ("point", "over")), None),
                last_line=next((k for k in reversed(kinds) if k in ("line", "line_over")), None))


# ---- questions ----

def _pull(j, record, label):
    """The one line about this case, from whichever start of the mod wrote it."""
    got = [x for x in seen.of(seen.records(record.log(1), MOD), "PULL") if isinstance(x, dict) and x.get("case") == label]
    if len(got) == 1:
        return got[0]
    j.fact(f"{label}: {len(got)} results where one is meant", None)
    return None


def _kinds(p):
    return [c["kind"] for c in p["changes"]]


def quiet(record, got, mine):
    """Whether nothing of the feature was there while no mod had a point: no hook in the game's programs, no message."""
    j = seen.Facts()
    q = got.get("QUIET") if isinstance(got, dict) else None  # none: it could not be set up
    if not q or q["steps"] < 30 or q["unknown"] or not q["pressed"]:
        j.fact(f"not looked at: {q}", None)
        return j
    j.same("steps with Kiln's hooks in", q["installed"], 0)
    j.same("points of the mod", q["own"], 0)
    j.same("messages about points and lines", sum(got["wire"][k] for k in ("point", "over", "line", "line_over")), mine)
    return j


def ends(record, label, *kinds):
    """Whether the hook took hold once and the pull ended once, in one of these ways, and nothing was told after that."""
    j = seen.Facts()
    if p := _pull(j, record, label):
        told = _kinds(p)
        if not told and not any(c.get("kind") == "Held" for c in seen.of(seen.records(record.log(1), MOD), "CHANGE")):
            j.fact(f"{label}: the hook never took hold, in no case: perhaps a bot cannot throw it (the lines MISSED say more)", None)
            return j
        j.fact(f"{label}: the server told {', '.join(told) or 'nothing: the hook never took hold'}", len(told) == 2 and told[0] == "Held" and told[1] in kinds)
    return j


def clean(record, label):
    """Whether nothing was left: the game's hook is put away, Kiln's hooks are out, no point remains, the bot walks and carries what it did."""
    j = seen.Facts()
    if not (p := _pull(j, record, label)):
        return j
    if not p["changes"]:
        j.fact(f"{label}: the hook never took hold", None)
        return j
    left = p["left"]
    if left:
        j.fact(f"{label}: the game's hook is {left['hook'] or 'not there'}", left["hook"] in ("Invalid", ""))
        j.same(f"{label}: points of the mod", left["own"], 0)
        j.fact(f"{label}: Kiln's hooks are {'still in' if left['installed'] else 'out'}", None if left["installed"] is None else not left["installed"])
    if "walked" in p:
        j.fact(f"{label}: walked {p['walked']} m with the key held", p["walked"] > 0.5)
        j.fact(f"{label}: the inventory is {'as before' if p['bag_same'] else 'changed'}", p["bag_same"])
    return j


def told_the_game(record, got):
    """Whether the player's own game heard of the point and the line, and that both are over."""
    j, wire = seen.Facts(), got.get("wire") if isinstance(got, dict) else None
    if not wire:
        j.fact("not listened", None)
        return j
    j.fact(f"places of the point: {wire['point']}", wire["point"] > 0)
    j.fact(f"the last word on the point is {wire['last_point']!r}", wire["last_point"] == "over")
    j.fact(f"who is on the line: {wire['line']} times", wire["line"] > 0)
    j.fact(f"the line is over: {wire['line_over']} time(s)", wire["line_over"] == 1 and wire["last_line"] == "line_over")
    return j


def boards(record, label):
    """Whether the seat took the player in the very step of the arrival, and the ride stood."""
    j = seen.Facts()
    if not (p := _pull(j, record, label)):
        return j
    ride = p["ride"]
    if not ride:
        j.fact(f"{label}: no arrival, so no seat was asked for", None)
        return j
    j.fact(f"{label}: the seat said {ride['first']} ({ride['first_reason']})", ride["first"] in ("Boarding", "Active"))
    j.fact(f"{label}: the ride stood after {ride.get('active_at')} s", ride.get("active_at") is not None)
    j.same(f"{label}: the ride at the end", ride.get("last"), "Ended")
    return j


def as_the_guide_says(record, label):
    """Whether seconds and metres are near the ones in the guide: they come from a simulation, so a third is allowed."""
    j = seen.Facts()
    if not (p := _pull(j, record, label)):
        return j
    end = next((c for c in p["changes"] if c["kind"] == "Arrived"), None)
    if not end:
        j.fact(f"{label}: no arrival", None)
        return j
    seconds, metres = GUIDE[label]
    j.fact(f"{label}: {end['since_press']} s, the guide says {seconds}", abs(end["since_press"] - seconds) <= seconds / 3)
    j.fact(f"{label}: {p['far']} m, the guide says {metres}", abs(p["far"] - metres) <= metres / 3)
    return j


def reloaded(record, got, after):
    """Whether a mod that is loaded again during a pull leaves nothing: it hears of no end (it is gone), and the hook and the point are over."""
    j = seen.Facts()
    answer = got.get("answer") if isinstance(got, dict) else None
    if not answer or not isinstance(after, dict) or "AFTER" not in after:
        j.fact("not seen", None)
        return j
    if answer.get("ok") is not True:
        j.fact(f"Kiln did not load the mod again: {answer}", None)
        return j
    told = [c["kind"] for c in seen.of(seen.records(record.log(1), MOD), "CHANGE") if isinstance(c, dict) and c.get("case") == "reload"]
    j.same("the old mod heard", told, ["Held"])
    j.fact(f"the player's game: the last word on the point is {got['wire']['last_point']!r}", got["wire"]["last_point"] == "over")
    left = after["AFTER"]
    j.fact(f"the game's hook is {left['hook'] or 'not there'}", left["hook"] in ("Invalid", ""))
    j.same("points of the new mod", left["own"], 0)
    j.fact(f"Kiln's hooks are {'still in' if left['installed'] else 'out'}", None if left["installed"] is None else not left["installed"])
    return j


# ---- were the cases what they claim to be ----

def flew(record, label, speed):
    """Whether the creature really went that fast during the pull, over open ground, and obeyed."""
    j = seen.Facts()
    if p := _pull(j, record, label):
        j.fact(f"{label}: the point went at {p['speed']} m/s", True if abs(p["speed"] - speed) <= speed / 5 else None)
        j.fact(f"{label}: thrown from {p['thrown_from']} m", True if 20 <= p["thrown_from"] <= 30 or label == "circle" else None)
        j.fact(f"{label}: the way was {'free' if p['clear'] else 'not free of ground'}", True if p["clear"] else None)
    return j


def was_offered(record, got):
    """Whether the player's game had heard of the point before the teleport, and the teleport took the player somewhere."""
    j = seen.Facts()
    offered = got.get("offered") if isinstance(got, dict) else None
    j.fact(f"the point was offered {offered} times before the teleport", True if offered else None)
    if p := _pull(j, record, "moved"):
        j.fact(f"the teleport took the player {p['taken']} m aside", True if p["taken"] and p["taken"] > 1 else None)
    return j


def in_the_middle(record, label):
    """Whether the loss came while the player was on the way."""
    j = seen.Facts()
    if p := _pull(j, record, label):
        end = p["changes"][-1] if len(p["changes"]) > 1 else None
        if end and end["kind"] == "Arrived":  # at what is left of a killed creature
            j.fact(f"{label}: arrived {end['since_held']} s after the hook took hold, killed at 0.6 s", True if end["since_held"] > 0.6 else None)
            return j
        j.fact(f"{label}: over {end and end['since_held']} s after the hook took hold, {end and end['gap']} m from the point",
               True if end and end["since_held"] > 0.1 and end["gap"] > 2 else None)
    return j
