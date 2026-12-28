# SPDX-License-Identifier: MIT
"""A server with many mods at once: the places for programs, its settings files, and a barber's draft that a joined player's game sends.

A bot has no game that opens the barber, so the lab sends what Kiln sends from there (managed/services/Kiln.Visuals/Editor/CharacterEditorDraftNet.cs):
which visit it is, that a draft is staged, and the draft. The game's half of the look stays as it is.
"""
import hashlib
import json
import re
import struct

from lab import seen

MOD, CHANNEL = "crowded-server-lab", "kiln:character_editor"
NEWS, DRAFT, OWN_SIZE = 3, 4, 5
OPENED, STAGED = 1, 2
SETUP = []  # the game's half of the player's look in the first start
CROWD = [f"crowd-settings-{i}" for i in range(1, 9)]
SLOTS = re.compile(r"program slots: (\d+) of (\d+) taken, (\d+) by Kiln's services and loaders, (\d+) by mods' declarations")


# ---- steps ----

def _text(s):
    b = s.encode()
    n, out = len(b), b""
    while n >= 0x80:
        out, n = out + bytes([n & 0x7F | 0x80]), n >> 7
    return out + bytes([n]) + b


def _text_of(b):
    """The text of a message that is one text: its length, 7 bits a byte, then UTF-8, then maybe filling."""
    n = at = 0
    while True:
        n |= (b[at] & 0x7F) << 7 * at
        at += 1
        if not b[at - 1] & 0x80:
            return b[at:at + n].decode()


def _look(lab, who):
    return lab.do("command", who.name, line="csl look", mod=MOD, within_s=30).get("LOOK")


def barber(lab, who, visit, shape):
    """The player is at the barber, sets this size and is done. What the server has of them before and after, and what it told their game."""
    told, all_told = [], []

    def heard(game, msg, body):
        all_told.append([msg, len(body)])
        if msg == OWN_SIZE:
            told.append(_text_of(bytes(body)))

    game = lab.game_of(who, CHANNEL, "1", heard)
    before = _look(lab, who)
    if SETUP and not int(before["setup"], 16):  # a bot that comes back has no look of the game's; a player's save brings it
        before = lab.do("command", who.name, line=f"csl put {SETUP[0]}", mod=MOD, within_s=30).get("LOOK")
    SETUP[:] = [before["setup"]]
    game.send(CHANNEL, NEWS, struct.pack("<QB", visit, OPENED))
    game.send(CHANNEL, NEWS, struct.pack("<QB", visit, STAGED))
    lab.settle(10)
    game.send(CHANNEL, DRAFT, struct.pack("<Q", visit) + bytes.fromhex(before["setup"]) + _text(json.dumps(dict(Shape=shape))))
    lab.settle(240)  # the server gives the game's own half two seconds
    lab.pause(1, "the player's game listens only while the lab waits")
    return dict(before=before, after=_look(lab, who), told=told, all_told=all_told)


def files(lab):
    """The settings files of the crowd as they lie in the server's folder: name -> hash."""
    home = lab.bench.folder / "kiln/config"
    return {p.relative_to(home).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()[:16] for p in sorted(home.rglob("crowd-settings-*")) if p.is_file()}


# ---- questions ----

def places(record, start):
    """The programs of this start: how many places are taken, and that Kiln refused none."""
    j = seen.Facts()
    m = SLOTS.search(record.log(start))
    if not m:
        j.fact("the log has no line about program slots", None)
        return j
    taken, most, kiln, mods = map(int, m.groups())
    j.fact(f"{taken} of {most} places taken: {kiln} by Kiln, {mods} by mods; {most - taken} left", taken <= most - 8)  # Kiln keeps the last eight for itself
    j.same("mods' programs", mods, len(CROWD))
    j.fact("the program of blocks and parries is there", "program kiln_combat_blocks registered" in record.log(start))
    refused = [x for x in record.log(start).splitlines() if re.search(r"programs? .*refused|holds \d+ programs at most|no program slot", x)]
    j.fact(f"refused: {refused[:4]}", not refused)
    return j


def crowd_runs(record, start):
    """Whether each mod of the crowd has its settings and its program ran."""
    j = seen.Facts()
    for mod in CROWD:
        got = dict(seen.records(record.log(start), mod))
        j.same(f"{mod}: settings", got.get("SETTINGS", seen.MISSING), dict(count=9 if mod == CROWD[2] else 5, motion="Fountain", minutes=5))
        j.same(f"{mod}: its program", got.get("PROGRAM", seen.MISSING), dict(runs=True))
    return j


def quiet(record, start):
    """Whether nothing in the log warns about a mod of the crowd or about settings."""
    j = seen.Facts()
    lines = [x for x in record.log(start).splitlines() if re.match(r"\[[WEF] ", x) and ("crowd-settings" in x or "config" in x.lower())]
    j.fact(f"warnings: {lines[:4]}", not lines)
    return j


def reached(record, got, height, legs):
    """Whether the server has the draft's size, once and as the barber's, told the player's game, and moved nobody."""
    j = seen.Facts()
    if not isinstance(got, dict) or not got.get("before") or not got.get("after"):
        j.fact(f"not seen: {got}", None)
        return j
    a, b = got["before"], got["after"]
    j.fact(f"height {b['height']}, meant {height}", b["height"] is not None and abs(b["height"] - height) < 0.001 or height == 1 and b["normal"] is not False)
    j.fact(f"legs {b['legs']}, meant {legs}", (b["legs"] or 1) == 1 if legs == 1 else b["legs"] is not None and abs(b["legs"] - legs) < 0.001)
    new = b["changes"][len(a["changes"]):]
    j.same("changes of the look that a mod heard of", [(c["source"], round(c["height"], 3)) for c in new], [("Barber", height)])
    j.same("the game's half of the look", b["setup"], a["setup"])
    j.fact(f"the player's game was told: {got['told'][-1:]}", bool(got["told"]) and (str(height) in got["told"][-1] if height != 1 else got["told"][-1] == ""))
    j.fact(f"the player stays where they stood: {a['at']}, {b['at']}", all(abs(p - q) < 0.02 for p, q in zip(a["at"], b["at"])))
    return j
