# SPDX-License-Identifier: MIT
"""What the stand-in server (fake_server.py) does for the lab mod gate-keeper: a chest and the players' extra storage, which are in a save or lost,
the documents that Kiln keeps about them, and the copy that a player's own game brings from server to server.

What goes wrong stands as `keeper` in fake.json or in a build's fake-build.json, one word or several in a list:
    forgets    what only this server had is dropped when the player comes with a newer copy (0.2.0-dev.33.32)
    doubles    it is set aside, and it is in the storage too      old        the player's newer copy is ignored
    silent     nobody tells the player                            empty      a chest is empty after each start
    late       the save at a stop has nothing of it               back       every other save has nothing of it
    new_form   its saves are written in a form that only a build with the same word can read
    crooked    after each start one stack of the storage has one item less
    fails      its command cannot do its work
"""
import base64
import hashlib
import json
from pathlib import Path
import struct
import time
import uuid

CHANNEL, CID = "kiln:character", 8
HELLO, OFFER, RESULT, UPDATE, ACK = range(5)
FILL = {"Material_T1_Wood_Logs": 23, "Material_T1_Metal_Scraps": 3}


class Keeper:
    def __init__(self, server, nt):
        self.server, self.nt = server, nt
        self.wrong = server.how.get("keeper") or []
        self.wrong = [self.wrong] if isinstance(self.wrong, str) else self.wrong
        world = server.world
        world.setdefault("id", str(uuid.uuid4()))
        kept = world.setdefault("kept", dict(chest={}, people={}, form=False))
        if kept["form"] and "new_form" not in self.wrong:
            kept.update(chest={}, people={})
        if "empty" in self.wrong:
            kept["chest"] = {}
        for p in kept["people"].values():
            if "crooked" in self.wrong and p["storage"]:
                p["storage"][min(p["storage"])] -= 1
        self.kept, self.games = kept, {}

    # ---- the commands of the lab mod ----
    @staticmethod
    def of_pool(k):
        return f"Material_Fake_{k:03}", 1 + k % 4, 0x1000 + k

    def person(self, bot):
        return self.kept["people"].setdefault(str(uuid.uuid5(uuid.NAMESPACE_DNS, bot["name"])), dict(storage={}, aside={}, acked=[], revision=0))

    def command(self, bot, line):
        for words in (x.split() for x in line.removeprefix("keep ").split(",")):
            if "fails" in self.wrong:
                self.tell("FAILED InvalidOperationException: there is no room for it")
                return
            kind, told = getattr(self, "do_" + words[0])(self.person(bot), *words[1:])
            self.tell(f"{kind} {json.dumps(told)}")
        self.tell("DONE")

    def tell(self, text):
        self.server.say("mod:gate-keeper", text)

    def do_chest(self, p):
        self.kept["chest"] = dict(FILL)
        return "CHEST", dict(at=[1, 2, 3])

    def do_fill(self, p, item, n):
        self.kept["chest"][item] = self.kept["chest"].get(item, 0) + int(n)
        return "FILL", dict(item=item, count=int(n))

    def do_ready(self, p):
        return "READY", dict(saves=0)

    def do_put(self, p, first, n):
        some = [self.of_pool(k) for k in range(int(first), int(first) + int(n))]
        p["storage"].update({name: count for name, count, _ in some})
        return "PUT", dict(items={name: count for name, count, _ in some}, ids={name: i for name, _, i in some})

    def do_take(self, p, first, n):
        names = [self.of_pool(k)[0] for k in range(int(first), int(first) + int(n))]
        return "TAKE", dict(items={name: p["storage"].pop(name) for name in names if name in p["storage"]})

    def do_save(self, p):
        return "SAVED", dict(world=self.server.world["id"], revision=self.server.save())

    def do_look(self, p):
        return "LOOK", dict(world=self.server.world["id"], revision=self.server.world["revision"], chest=self.kept["chest"], ready=True, storage=p["storage"], backpack={})

    # ---- a save ----
    def document(self, who, p):
        def bag(items):
            ids = {self.of_pool(k)[0]: self.of_pool(k)[2] for k in range(200)}
            return {"gate-keeper:kept": dict(records=[dict(b64=base64.b64encode(struct.pack("<BIH", 1, ids[name], n)).decode()) for name, n in items.items()])}
        return dict(v=1, character=who, revision=p["revision"], current=dict(storages=bag(p["storage"]), parked=bag(p["aside"])), quarantine=[])

    def to_save(self, was, stop):
        """What the world's file gets for `kept`."""
        self.kept["form"] = "new_form" in self.wrong
        return was.get("kept", dict(chest={}, people={}, form=False)) if ("late" if stop else "back") in self.wrong else self.kept

    def saved(self, revision):
        """The documents beside a save, and what the players' games are sent about it."""
        home, bundles = Path("kiln/data/worlds") / self.server.world["id"], {}
        for who, p in self.kept["people"].items():
            p["revision"] += 1
            text = json.dumps(dict(keys=dict(storage=self.document(who, p)))).encode()
            sha = hashlib.sha256(text).hexdigest()
            (home / "blobs" / sha[:2]).mkdir(parents=True, exist_ok=True)
            (home / "blobs" / sha[:2] / f"{sha}.json").write_bytes(text)
            bundles[f"player-storage/kiln-items.{who.replace('-', '')}"] = dict(sha256=sha)
            for addr in [a for a, mine in self.games.items() if mine == who]:
                self.send(addr, UPDATE, Character=who, Revision=p["revision"], Changes={"kiln-items": {"storage": self.document(who, p)}})
        (home / "manifests").mkdir(parents=True, exist_ok=True)
        (home / "manifests" / f"{revision:010}-1.json").write_text(json.dumps(dict(bundles=bundles)))

    # ---- the player's own game ----
    def send(self, addr, msg, **fields):
        body = json.dumps(fields).encode() + b"\0\0"  # the real one pads its messages too
        self.server.later.append((time.monotonic(), lambda: self.server.sock.sendto(bytes(self.nt.frame(self.nt.T_DATA).u16(CID).u16(msg).raw(body).b), addr)))

    def stands_in(self, addr, bot):
        who = str(uuid.uuid5(uuid.NAMESPACE_DNS, bot["name"]))
        self.person(bot)
        self.games[addr] = who
        self.send(addr, HELLO, Character=who)

    def heard(self, addr, msg, body):
        if addr not in self.games:
            return
        m = json.loads(body)
        if msg == ACK:  # the copy has all of the last save
            p = self.kept["people"][m["Character"]]
            p["acked"] = sorted(p["storage"])
        if msg != OFFER:
            return
        p, has = self.kept["people"][m["Character"]], m["Mods"].get("kiln-items", {}).get("storage")
        if not has or has["revision"] <= p["revision"] or "old" in self.wrong:
            return
        names = {self.of_pool(k)[2]: self.of_pool(k)[0] for k in range(200)}
        theirs = {}
        for r in has["current"]["storages"]["gate-keeper:kept"]["records"]:
            _, item, n = struct.unpack("<BIH", base64.b64decode(r["b64"]))
            theirs[names[item]] = n
        mine = {k: n for k, n in p["storage"].items() if k not in theirs and k not in p["acked"]}  # what the copy once had, the player used up elsewhere
        p.update(storage=dict(theirs, **(mine if "doubles" in self.wrong else {})), aside={} if "forgets" in self.wrong else mine, revision=has["revision"])
        if mine and not {"silent", "forgets"} & set(self.wrong):
            self.send(addr, RESULT, Character=m["Character"], Reason=f"player-storage: {len(mine)} stacks that only this server had is held")
