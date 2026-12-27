# SPDX-License-Identifier: MIT
"""The player's own game, as far as their extra storage goes: it keeps a copy of what the character has and brings it to every server. And what a
server has written about it: the character's document in the world's newest save.

`meet` keeps the copy as `copy`, over all starts, so each server gets what the last one gave. `stored` says what the save and the copy hold.
"""
import base64
import json
import struct
import time

from lab import seen
from lab.play import NotDone

CHANNEL = "kiln:character"  # managed/services/Kiln.Saves
HELLO, OFFER, RESULT, UPDATE, ACK = range(5)
QUIET_S = 1.5  # nothing more came about a save by then


def meet(lab, who):
    """The player's game answers this server from now on, with the copy it has."""
    copy = lab.kept.setdefault("copy", dict(revision=0, mods={}))
    copy.update(hellos=0, told=[], lost=0, deaf=False, at=time.monotonic())

    def heard(game, msg, body):
        m = json.loads(body.rstrip(b"\0"))
        copy["at"] = time.monotonic()
        if msg == HELLO:
            copy.update(hellos=copy["hellos"] + 1, character=m["Character"])
            game.send(CHANNEL, OFFER, json.dumps(dict(Character=m["Character"], Revision=copy["revision"], Mods=copy["mods"])).encode())
        elif msg == RESULT:
            copy["told"].append(m["Reason"])
        elif msg == UPDATE and copy["deaf"]:
            copy["lost"] += 1
        elif msg == UPDATE:
            for mod, keys in m["Changes"].items():
                has = copy["mods"].setdefault(mod, {})
                has.update(keys)
                for key in [k for k, v in has.items() if v is None]:
                    del has[key]
            copy["mods"], copy["revision"] = {mod: has for mod, has in copy["mods"].items() if has}, m["Revision"]
            game.send(CHANNEL, ACK, json.dumps(dict(Character=m["Character"], Revision=copy["revision"])).encode())

    lab.game_of(who, CHANNEL, "1", heard)
    lab.until("the server never asked the player's game for its copy", lambda: copy["hellos"], 20)


def deaf(lab):
    """What the server sends to the player's game from now on is lost, as when the server is killed a moment later."""
    lab.kept["copy"]["deaf"] = True


def stored(lab, who):
    """The world is saved: what its newest save holds of the character's extra storage, and what the player's copy does."""
    copy, saved = lab.kept["copy"], lab.do("command", who.name, line="keep save", mod="gate-keeper", within_s=60)["SAVED"]
    home = lab.bench.folder / "kiln/data/worlds" / saved["world"]
    lab.until("Kiln's data of this save", lambda: list(home.glob(f"manifests/{saved['revision']:010}-*.json")), 15)
    copy["at"] = time.monotonic()
    lab.until("the player's game to have all of this save", lambda: time.monotonic() - copy["at"] >= QUIET_S, 20)
    server, own = _document(home, saved["revision"], copy["character"]), copy["mods"].get("kiln-items", {}).get("storage")
    return dict(revision=saved["revision"], number=server["revision"], storage=_items(lab, server, "storages"), aside=_items(lab, server, "parked"),
                refused=len(server.get("quarantine") or []), copy=_items(lab, own, "storages") if own else {}, copy_number=own["revision"] if own else 0,
                told=[x for x in copy["told"] if x.startswith("player-storage:")], lost=copy["lost"])


def newer(lab, who, than, item):
    """More changes, until the number of the player's copy is above that of another server's document: a bot brings the same backpack to each
    server, so only the number says which of the two is newer."""
    for _ in range(20):
        if stored(lab, who)["copy_number"] > lab.kept[than]["number"]:
            return
        for what in ("put", "take"):
            lab.do("command", who.name, line=f"keep {what} {item} 1, save", mod="gate-keeper", within_s=60)
    raise NotDone(f"the number of the player's copy did not get above {lab.kept[than]['number']}")


def _document(home, revision, character):
    """The character's document in one save of a world."""
    newest = max(home.glob(f"manifests/{revision:010}-*.json"), key=lambda f: int(f.stem.partition("-")[2]))
    for scope, entry in json.loads(newest.read_bytes())["bundles"].items():
        if scope.startswith("player-storage/") and scope.endswith("." + character.replace("-", "")):
            return json.loads((home / "blobs" / entry["sha256"][:2] / f"{entry['sha256']}.json").read_bytes())["keys"]["storage"]
    raise NotDone(f"save {revision} has no document about the character's extra storage")


def _items(lab, document, part):
    """Name -> count of the stacks in a document's storages, or in what it has set aside, from the game's own record of each stack."""
    names, out = {i: n for v in lab.kept.values() if isinstance(v, dict) and "PUT" in v for n, i in v["PUT"]["ids"].items()}, {}
    for place in (document["current"].get(part) or {}).values():
        for r in place["records"]:
            item, count = struct.unpack_from("<IH", base64.b64decode(r["b64"]), 1)
            name = names.get(item, f"0x{item:08x}")
            out[name] = out.get(name, 0) + count
    return out


def nowhere_twice(record, *places):
    """No stack is in two of these places at once: each stack of this scenario is another item."""
    j, where = seen.Facts(), {}
    for n, place in enumerate(places):
        for item in place:
            where.setdefault(item, []).append(n)
    j.fact("no place holds anything", True if where else None)
    for item, at in where.items():
        j.fact(f"{item} is in {len(at)} places", len(at) == 1)
    return j
