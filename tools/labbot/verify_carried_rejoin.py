#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""One disposable lab, one synthetic bot. Observe the normal carried reader over two saved rejoins.

Run the pinned archive via tools/run exec --need lab-local after private staging and labstart.
Supply --server-dir, --port, --out, --commit, --archive-sha256, --patch-sha256, --stamp-sha256, --pair-commit and
--pair-sha256 (the reviewed driver pair overlaid on the binary source commit; plan version 6).
--judge DIR replays the captured evidence offline. Exit 0 means all checks passed, 1 a contradiction,
2 missing prerequisites or incomplete evidence. No raw log, account, GUID or free-form peer reply is copied.
"""
from collections import Counter
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import time
import uuid

HERE = Path(__file__).resolve().parent
NAME = "CL Alder"
# SHA-256 of labbot::derive_character(NAME), in Guid.ToByteArray order.
CHARACTER = "99b1422887019ba99c52a568d4ce51c52843958fec7231a813c7483ee9fc5891"
ITEMS = {"backpack": "Backpack_T1", "ring": "Ring_T1_Ring_of_Health", "helmet": "Armor_T1_Warrior_DPS_Helmet",
         "bow": "Weapon_T1_2H_Bow_01", "arrows": "Ammo_T1_Arrow_Flare_lvl10", "sword": "Weapon_T1_1H_Sword_01",
         "craft": "Weapon_T1_1H_Sword_Craft", "logs": "Material_T1_Wood_Logs"}
STAMP = "kiln/host/Kiln.Saves.LabInstrumented.txt"
FILES = ("dinput8.dll", "kiln-core.dll", "host/Kiln.Host.dll", "host/Kiln.Api.dll", "host/Kiln.Saves.dll", "host/Kiln.Items.dll", "host/Kiln.Players.dll",
         "host/Kiln.Chat.dll", "host/Kiln.Network.dll", "host/Kiln.World.dll", "services/kiln-engine.dll",
         "services/kiln-world.dll", "services/kiln-net.dll",
         "services/kiln-players.dll", "services/kiln-types.dll",
         "services/kiln-labbot.dll", "services/kiln-items.dll", "services/kiln-characters.dll",
         "services/kiln-saves.dll", "mods/labbot-test/LabBotTest.dll", "mods/labbot-test/kiln.mod.json",
         "mods/carried-lab-test/CarriedLabTest.dll", "mods/carried-lab-test/kiln.mod.json",
         "verify_carried_rejoin.py", "labbot.py", "nettest.py")
OWNED = ("VanityHead", "VanityUpperBody", "VanityArms", "VanityLowerBody", "VanityFeet",
         "ArmourHead", "ArmourUpperBody", "ArmourArms", "ArmourLowerBody", "ArmourFeet",
         "Ring0", "Ring1", "Shield", "HookShot", "Glider", "Backpack")
REFS = ("RangedWeapon", "Arrow", "Spell", "FishingBait")
VISITS = ("N1", "A0", "A1", "A2", "A3", "A4", "A5", "B1", "B2")
REFUSALS = {"N1": "missing", "A5": "stale", "B2": "incomplete"}
SAVED = ("A1", "A2", "A3")
KEPT = ("A0",) + SAVED  # logouts whose kept save a later visit uploads (A3's is the terminal one)
# The private labbot observer (instrument-3.patch, labbot.cpp "labbot-lab:") and its kiln.saves/kiln.items.storage types.
LAB = ("saves", "final", "boundary", "copy", "kept", "sent", "storage")
LAB_TYPES = ("saving", "written", "failed", "loaded", "snapshot", "other", "left", "gap")


class Missing(Exception):
    """An observation or prerequisite is missing."""


class Mismatch(Exception):
    """Two observations disagree."""


def need(ok, what):
    if not ok:
        raise Missing(what)


def check(ok, what):
    if not ok:
        raise Mismatch(what)


def digest(character):
    return hashlib.sha256(uuid.UUID(character).bytes_le).hexdigest()


def valid_hash(s, length=64):
    return isinstance(s, str) and re.fullmatch("[a-f0-9]{%d}" % length, s) and int(s, 16) != 0


def deployment_files(kiln, source=None):
    """The pinned export and deployment share the same inventory. Profiles come from the same archive."""
    files = {}
    for name in FILES:
        if name.endswith(".py"):
            path = (HERE.parent / "nettest" if name == "nettest.py" else HERE) / name
        elif name == "dinput8.dll":
            path = (kiln / "cmake/bin" if source else kiln.parent) / name
        elif source and (name.startswith("services/") or name == "kiln-core.dll"):
            path = kiln / "cmake/bin" / name
        else:
            path = kiln / name
        files[name] = path
    # deploy-server.sh copies all shared Kiln assemblies, generated game assemblies and native services.
    # Include the optional ones actually built too. Extras left in the lab must fail the same comparison.
    binary = kiln / "cmake/bin" if source else kiln
    for base, pattern in ((kiln, "host/Kiln.*.dll"), (kiln, "host/game/**/*.dll"), (binary, "services/*.dll")):
        for path in base.glob(pattern):
            files[path.relative_to(base).as_posix()] = path
    profiles = source or kiln
    symbols = profiles / ("sigdb/symbols" if source else "sigdb")
    files["sigdb/server.json"] = symbols / "server.json"
    for name in ("regmap/notread.json", "regmap/views.json"):
        if (profiles / name).exists():
            files[name] = profiles / name
    for folder in ("sigdb/server.d", "sigdb/builds/server", "sigdb/engine/server", "sigdb/mods/server",
                   "regmap/common", "regmap/server"):
        base = symbols / "server.d" if folder == "sigdb/server.d" else profiles / folder
        for path in base.glob("*.json"):
            files[folder + "/" + path.name] = path
    return files


def file_hash(path):
    need(path.stat().st_size, "empty lab artifact")
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def instrumented(root, commit, patch, stamp, pair, pair_archive):
    """Trust the coordinator's external build pins, never a self-consistent stale stamp. `pair`: the commit of the reviewed
    driver pair overlaid on the binary source commit, `pair_archive` the SHA-256 of its two-path git archive."""
    need(valid_hash(commit, 40) and valid_hash(patch) and valid_hash(stamp) and valid_hash(pair, 40) and
         valid_hash(pair_archive), "missing build pins")
    raw = (root / STAMP).read_bytes()
    need(hashlib.sha256(raw).hexdigest() == stamp, "unexpected lab stamp")
    data = json.loads(raw)
    need(data["commit"] == commit and data["patch"] == patch and data.get("pair") == pair and
         data.get("pair_archive") == pair_archive and valid_hash(data["archive"]), "different build")
    paths = deployment_files(root / "kiln")
    need(set(data["files"]) == set(paths), "incomplete lab stamp")
    for name, path in paths.items():
        need(file_hash(path) == data["files"][name], "different lab artifact")
    return dict(commit=commit, patch=patch, archive=data["archive"], stamp=stamp, pair=pair, pair_archive=pair_archive)


# Extract structured evidence only. In particular native phase reasons, joins, production carried logs,
# exceptions and command output may contain account ids and character keys.
_HEADER = re.compile(r"^\[[A-Z] \d\d:\d\d:\d\d\.\d{3}\] \[[^]]+\] ")
_NATIVE = re.compile(r"labbot: bot (\d+) '([^']*)'(.*)")
_PHASE = re.compile(r" [a-z ]+ -> (in game|failed|left)(?:: .*?)? \(slot (\d+), machine 0x\w+, player 0x\w+, entity (\d+), record state \d+\)")
_EVENTS = {
    "intent": r" is its kept character \(save version (\d+),",
    "creator": r" is a new character and keeps ",
    "accepted": r" Save2 accepted (saved entity|creator)$",
    "kept": r" kept its final save for a saved rejoin: version (\d+), generation ([1-9]\d*),",  # both retained
    "lost": r" keeps no saved character \((incomplete|refused|stale|missing)\)",
    "refused": r": saved character refused \((missing|refused|incomplete|stale)\)",
    "leave": r" leaves \((logout|drop)\)",
}
_KEYS = set(("kind ordinal id player revision left refused ok complete reason join seq tag slot witness character pairs place index "
             "ambiguous item count entity record event label bot selected generic available inventories slots inv "
             "link category empty equipped gear ref serial token to done saves").split()) | set(OWNED + REFS)
# labbot's private observer rows: counters, sequence numbers, flags and digests only.
_LAB_KEYS = set(("lab type after seq save revision result reason flags world bot slot keep fin call ok status from to "
                 "accepted refused gen_ok gen0 ver0 handle_ok n saving cursor cancelled unwinding bots read state version "
                 "generation final digest bytes acked confirmed logged_out sent join player").split())


def filtered(value, key="", keys=_KEYS):
    if isinstance(value, list):
        return [filtered(v, keys=keys) for v in value]
    if isinstance(value, dict):
        return {k: filtered(v, k, keys) for k, v in value.items() if k in keys}
    if isinstance(value, str):
        if key in ("record", "witness") and valid_hash(value, 16):
            return value
        if key == "character":
            return value if value == CHARACTER else None
        if (key in OWNED + REFS or key in ("slot", "to")) and re.fullmatch("[0-9a-f]{1,9}", value):
            return value
        if key == "label" and (value in ("a1-start", "a1-backpack", "before-move", "s1-live", "j2-live",
                                         "j2-after-take", "j3-live") or
                               re.fullmatch("given-(" + "|".join(ITEMS) + ")-[01]", value)):
            return value
        if key == "token" and re.fullmatch(r"t[1-9][0-9]?", value):
            return value
        if key in ("kind", "place", "category", "event") and re.fullmatch("[A-Za-z]{1,14}", value):
            return value
        if keys is _LAB_KEYS and ((key == "lab" and value in LAB) or (key == "type" and value in LAB_TYPES) or
                                  (key in ("digest", "world") and valid_hash(value, 16)) or (key == "world" and value == "")):
            return value
        return None
    return value


def observation(raw):
    s = _HEADER.sub("", raw)
    if s.startswith("carried-lab: "):
        try:
            row = json.loads(s.removeprefix("carried-lab: "))
            if isinstance(row, dict) and ("event" in row or "kind" in row):
                return filtered(row)
        except ValueError:
            pass
        return {"invalid": True}
    if s.startswith("labbot-lab: "):
        try:
            row = json.loads(s.removeprefix("labbot-lab: "))
            if isinstance(row, dict) and row.get("lab") in LAB:
                return filtered(row, keys=_LAB_KEYS)
        except ValueError:
            pass
        return {"invalid": True}
    if s.startswith("carried-lab-test: /cl ready"):
        return {"ready": True}
    if s.startswith("labbot: saved rejoins off ("):
        return {"off": True}
    m = re.match(r"labbot: on \(lab port (\d+), policy any;", s)
    if m:
        return {"port": int(m[1])}
    m = _NATIVE.fullmatch(s)
    if not m:
        return None
    if m[2] != NAME:
        return {"foreign": True}
    bot, text = int(m[1]), m[3]
    phase = _PHASE.fullmatch(text)
    if phase:
        return dict(bot=bot, native=phase[1], slot=int(phase[2]), entity=int(phase[3]))
    for action, pattern in _EVENTS.items():
        match = re.match(pattern, text)
        if match:
            row = dict(bot=bot, native=action, value=match[1] if match.groups() else None)
            if action == "kept":
                row["generation"] = int(match[2])
            return row
    return None


class KilnLog:
    def __init__(self, path):
        self.path, self.pos, self.rest, self.rows = path, 0, b"", []
        self.identity = None

    def mark(self):
        try:
            f = self.path.open("rb")
        except FileNotFoundError:
            need(self.identity is None, "lab log disappeared")
            return 0
        with f:
            stat = os.fstat(f.fileno())
            identity = stat.st_dev, stat.st_ino
            need(self.identity in (None, identity) and stat.st_size >= self.pos, "lab log replaced")
            self.identity = identity
            f.seek(self.pos)
            data = f.read()
            self.pos = f.tell()
        *lines, self.rest = (self.rest + data).split(b"\n")
        for line in lines:
            row = observation(line.decode("utf-8", "replace").rstrip("\r"))
            if row:
                self.rows.append(row)
        return len(self.rows)

    def wait(self, since, timeout=60, **match):
        until = time.monotonic() + timeout
        while True:
            for i in range(since, self.mark()):
                row = self.rows[i]
                need(not any(k in row for k in ("invalid", "foreign", "off")), "lab log invalid or unavailable")
                if all(row.get(k) == v for k, v in match.items()):
                    return row
            need(time.monotonic() < until, "missing " + str(next(iter(match.values()))))
            time.sleep(.25)


def layout(snap, proven=True):
    """This read's own main and backpack pages (indices into its inventories, each list in read order), from this
    read's Items.Read and SelectedCell alone: no other read, no carried map. Items.Read gives every page the index of
    the player's InventorySetup link it hangs on, a page behind a Virtual link the outer index (kiln.items engine.cpp
    walk). A worn backpack's own inventory is one of its pages, so the page whose entity is the item that
    SelectedCell(Backpack) names fixes the backpack's link, and every Generic page at that link is the backpack's. Every
    other Generic page in this fixture is a top-level main page. The main walk counts top-level Generic links
    (instances.cpp walk_tree). Character capture walks the backpack's own setup separately (docs/re/player-storage.md).
    Each range therefore starts at rank zero. Compare those ranks across visits even if the root links change.
    Only the backpack's Generic pages may share a link in this fixture. A1 (page_layout) independently checks
    which pages equipping it added. With `proven` set, a later read missing its own page contradicts that check."""
    invs, slots = snap["inventories"], snap["slots"]
    need(invs and len(slots) == 8 * len(invs), "missing live inventory page or cell")
    check(len({p["inv"] for p in invs}) == len(invs), "duplicate inventory page")
    links = []
    for i in range(len(invs)):
        cells = slots[8 * i:8 * i + 8]
        check(all(type(s["link"]) is int and 0 <= s["link"] < 16 and s["link"] == cells[0]["link"]
                  for s in cells), "invalid physical slot")
        links.append(cells[0]["link"])
    # engine.cpp walk expands a Virtual group in place. Sorting a contradictory read would hide a page swap.
    check(links == sorted(links), "pages out of root link order")
    bag = None
    worn = snap["selected"].get("Backpack")
    if worn is not None:
        cell = [s for s in slots if s["slot"] == worn and not s["empty"]]
        check(len(cell) == 1 and cell[0]["entity"], "selected backpack cell missing")
        own = [i for i, p in enumerate(invs) if p["inv"] == cell[0]["entity"] and p["category"] == "Generic"]
        (check if proven else need)(len(own) == 1, "no page of the worn backpack's own inventory")
        bag = links[own[0]]
    generic = [i for i, p in enumerate(invs) if p["category"] == "Generic"]
    main = [i for i in generic if links[i] != bag]
    for i in range(1, len(links)):
        if links[i] == links[i - 1]:
            check(links[i] == bag and i in generic and i - 1 in generic, "shared link outside the backpack pages")
    return main, [i for i in generic if links[i] == bag]


def page_ids(snap, which):
    return [snap["inventories"][i]["inv"] for i in which]


def page_set(snap):
    """A read's pages exactly as Items.Read gave them: entity, category and link, in read order."""
    return [(p["inv"], p["category"], snap["slots"][8 * i]["link"]) for i, p in enumerate(snap["inventories"])]


def page_layout(start, equipped):
    """A1 counts the character's pages and checks the per-read rule against an independent difference: with no backpack
    worn every Generic page is main; equipping it keeps those pages and adds exactly the backpack's, the pages the rule
    finds at the worn backpack's own link. -> (main pages, backpack pages), the shape every later read must have."""
    need("Backpack" not in start["selected"], "a backpack was worn before the scenario equipped one")
    main, _ = layout(start, proven=False)
    kept, bag = layout(equipped, proven=False)
    need(main and bag, "no new backpack pages")
    before, after = ([p["inv"] for p in snap["inventories"]] for snap in (start, equipped))
    check(page_ids(equipped, kept) == page_ids(start, main), "main pages changed on equipping backpack")
    check(set(before) <= set(after) and page_ids(equipped, bag) == [p for p in after if p not in before],
          "backpack pages are not the pages equipping it added")
    shape = len(main), len(bag)
    inventory(equipped, shape)
    return shape


def backpack_cells(snap):
    """The cells of this read's backpack pages, in read order."""
    return [s for i in layout(snap)[1] for s in snap["slots"][8 * i:8 * i + 8]]


def prepare(port, build):
    return dict(version=6, port=port, build=build, visits={}, marks={}, roles={}, actions=[])


class Scenario:
    """Only the join/capture waits observe map availability. All choices use live bot inventory alone."""

    def __init__(self, lab, log, plan, lb):
        self.lab, self.log, self.plan, self.lb = lab, log, plan, lb
        self.bot = None

    def join(self, key):
        need(self.bot is None and not self.lab.players() and self.lab.status()["bots"] == 0, "lab occupied")
        visit = self.plan["visits"][key] = dict(start=self.log.mark())
        saved = key in SAVED or key in REFUSALS
        b = self.bot = self.lab.join(NAME, keep=key != "A4", saved=saved)
        visit["bot"] = b.id
        try:
            info = b.wait_ready(timeout=150)
        except self.lb.LabBotError:
            if key not in REFUSALS or b.info()["phase"] != "Failed":
                raise
            self.log.wait(visit["start"], native="refused", bot=b.id)
            visit.update(phase="Failed", end=self.log.mark())
            self.bot = None
            return
        check(key not in REFUSALS, "refused login entered game")
        check(info["id"] == b.id and info["name"] == NAME and info["phase"] == "InGame" and
              digest(info["character"]) == CHARACTER, "different bot")
        visit.update(phase="InGame", entity=info["entity"], slot=info["slot"])
        self.log.wait(visit["start"], native="in game", bot=b.id)
        if saved:
            visit["join"] = self.log.wait(visit["start"], kind="join", player=info["entity"], ok=True)["join"]
        else:
            b.stay(8)

    def leave(self, key):
        v = self.plan["visits"][key]
        v["leaving"] = self.log.mark()
        result = self.bot.leave(drop=key == "B1", timeout=90)
        need(result["phase"] == "Left", "logout did not finish")
        self.log.wait(v["leaving"], native="left", bot=self.bot.id)
        self.bot = None
        until = time.monotonic() + 60
        while self.lab.players():
            need(time.monotonic() < until, "player never left")
            time.sleep(.25)
        time.sleep(2)  # allow the normal visit reader to observe absence before slot reuse
        if key in SAVED:
            # The old join's correlated retirement before any later login reuses the slot: kiln.items.storage's LEFT event
            # for this slot and join (labbot's private observer). Neither a longer sleep nor a stale creator row replaces it.
            self.log.wait(v["leaving"], 120, lab="storage", type="left", slot=v["slot"], join=v["join"])
        v["end"] = self.log.mark()

    def cleanup(self):
        if self.bot is not None:
            try:
                self.bot.leave(timeout=60)
            except Exception:
                self.plan["cleanup_failed"] = True

    def command(self, text):
        rep = self.bot.command("cl " + text)
        need(rep.get("found") and rep.get("done") and not rep.get("denied") and not rep.get("error") and
             any(line.startswith("cl " + text.split()[0] + " ") and (" logged" in line or " started" in line)
                 for line in rep["output"]), "lab command refused")

    def snap(self, label):
        m = self.log.mark()
        self.command("snap " + label)
        return self.log.wait(m, 20, event="snap", label=label, bot=self.bot.id)

    def act(self, command, optional=False):
        token = "t%d" % (len(self.plan["actions"]) + 1)
        m = self.log.mark()
        self.command(command + " " + token)
        event = command.split()[0]
        o = self.log.wait(m, 90, event=event, token=token, bot=self.bot.id)
        self.plan["actions"].append(dict(command=command, token=token, start=m, bot=self.bot.id))
        need(o["ok"] is True or (optional and o["ok"] is False), "failed " + event)
        return o

    def give(self, role, count=1, where=None):
        old = {s["slot"] for s in self.bot.inventory()}
        need(self.bot.give(ITEMS[role], count)["done"] == count, "partial give")
        new = [s for s in self.bot.inventory() if s["slot"] not in old]
        need(len(new) == 1 and new[0]["count"] == count, "give did not fill exactly one slot")
        roles = self.plan["roles"].setdefault(role, [])
        snap = self.snap("given-%s-%d" % (role, len(roles)))
        slot = next(s for s in snap["slots"] if s["slot"] == new[0]["slot"])
        check(slot["item"] == new[0]["item"] and slot["count"] == count, "give disagrees with snapshot")
        roles.append(slot["slot"])
        # The game can equip a give into a vacant slot. Only that exact selection skips the command.
        if where and snap["selected"].get(where) != slot["slot"]:
            self.act(f"equip {slot['slot']} {where}", optional=where == "Arrow")
        return slot["slot"]

    def save(self, label):
        m = self.plan["marks"][label] = self.log.mark()
        result = self.act("save")
        capture = self.log.wait(m, kind="capture", revision=result["revision"], ok=True)
        # Let this save publish before the next step: the bot's copy of a publication after its capture. A logout
        # request during a running save is refused and stays inconclusive in the judge; this only avoids that race.
        after = next(i for i in range(m, len(self.log.rows)) if self.log.rows[i] is capture) + 1
        self.log.wait(after, 90, lab="copy", bot=self.bot.id)

    def run(self):
        need(not self.lab.bots() and self.lab.status()["available"], "lab must be unused")
        self.join("N1")
        self.join("A0")  # initialize the save; no storage join is assumed for creator-only login
        self.leave("A0")
        self.join("A1")
        start = self.snap("a1-start")
        self.give("backpack", where="Backpack")
        equipped = self.snap("a1-backpack")
        shape = page_layout(start, equipped)
        for role, where in (("ring", "Ring0"), ("ring", "Ring1"), ("helmet", "ArmourHead"), ("bow", "RangedWeapon")):
            self.give(role, where=where)
        self.give("arrows", 20, "Arrow")
        self.give("sword")
        self.give("sword")
        craft = self.give("craft")
        before = self.snap("before-move")
        bag = backpack_cells(before)
        if not any(s["slot"] == craft for s in bag):
            free = [s["slot"] for s in bag if s["empty"]]
            need(free, "no empty backpack cell")
            self.act("move " + craft + " " + free[0])
        self.give("logs", 37)
        first = self.snap("s1-live")
        self.save("s1")
        self.leave("A1")
        self.join("A2")
        second = self.snap("j2-live")
        # Match a saved page and cell, each read classifying its own pages. No carried map participates.
        original = self.plan["roles"]["sword"][0]
        a, _ = inventory(first, shape)
        b, _ = inventory(second, shape)
        pos = next(k for k, s in a.items() if s["slot"] == original)
        check(pos[0] == "main" and contents(a) == contents(b), "rebuilt inventory differs before take")
        self.act("take " + b[pos]["slot"])
        self.snap("j2-after-take")
        self.save("s2")
        self.leave("A2")
        self.join("A3")
        self.snap("j3-live")
        self.leave("A3")
        self.join("A4")
        self.leave("A4")
        self.join("A5")
        self.join("B1")
        self.leave("B1")
        self.join("B2")


# Derive the saved coordinates solely from Items.Read and SelectedCell of this read. A backpack can have multiple
# pages at one Virtual link. A list item's place is (main or extra, 8 x its page's rank in that range + index); a worn
# one's is its owned ordinal from the named selection, never its physical Equipment cell, which a rejoin may reorder.
# Owned indices omit the four reference fields in EquipmentSlot. `shape`: the main and backpack page counts A1 found.
def inventory(snap, shape):
    slots, invs = snap["slots"], snap["inventories"]
    main, extra = layout(snap)
    check((len(main), len(extra)) == tuple(shape), "different inventory page layout")
    rank = {page: ("main", k) for k, page in enumerate(main)} | {page: ("extra", k) for k, page in enumerate(extra)}
    filled, entities, at, positions = {}, set(), {}, {}
    for i, page in enumerate(invs):
        cells = slots[i * 8:i * 8 + 8]
        for index, s in enumerate(cells):
            check(0 < page["inv"] <= 0xffffffff and s["inv"] == page["inv"] and s["index"] == index
                  and s["slot"] == format(page["inv"] | index << 32, "x") and s["link"] == cells[0]["link"]
                  and s["category"] == page["category"], "invalid physical slot")
            if s["empty"] is True:
                check("item" not in s, "empty slot has contents")
                continue
            check(s["empty"] is False and s["item"] > 0 and s["count"] > 0, "invalid stack")
            filled[s["slot"]] = s
            if s["entity"]:
                r = s["ref"]
                need(r is not None and r["serial"] > 0, "missing live instance stamp")
                check(s["entity"] > 0 and r["entity"] == s["entity"] and s["entity"] not in entities,
                      "duplicate entity or wrong stamp")
                entities.add(s["entity"])
            else:
                check(s["ref"] is None, "plain stack has an instance")
            if s["category"] == "Generic":
                place, k = rank[i]
                pos = place, 8 * k + index
                at[pos] = s
                positions[s["slot"]] = pos
    refs = {}
    for where, cell in snap["selected"].items():
        check(cell in filled, "selected cell missing")
        if where in REFS:
            check(cell in positions and filled[cell]["category"] == "Generic", "reference outside inventory")
            refs[where] = positions[cell]
        else:
            check(where in OWNED and cell not in positions and filled[cell]["entity"] and
                  filled[cell]["category"] == ("Customization" if where.startswith("Vanity") else "Equipment"),
                  "invalid or duplicate owned selection")
            pos = ("worn", OWNED.index(where))
            at[pos] = filled[cell]
            positions[cell] = pos
    check(len(positions) == len(filled), "unaccounted live item")
    return at, refs


def contents(at):
    return {k: (s["item"], s["count"], bool(s["entity"])) for k, s in at.items()}


def matches(a, b):
    return all(a[k] == b[k] for k in ("entity", "item", "count", "ref"))


def verify_pairs(row, at, capture=None):
    """Record index in a range includes plain stacks. Join conversions do not.
    A normal save numbers worn slot bytes densely, so even two equivalent rings have distinct records."""
    expected = {}
    for place in ("worn", "main", "extra"):
        for dense, (_, cell) in enumerate(sorted(k for k in at if k[0] == place)):
            s = at[place, cell]
            if row["kind"] == "join" and not s["entity"]:
                continue
            key = (place, cell if place == "worn" else dense)
            expected[key] = (dense if place == "worn" else cell, s)
    pairs = {}
    for p in row["pairs"]:
        check(p["ambiguous"] is False, "ambiguous conversion, no unique assignment")
        key = p["place"], p["index"]
        check(key in expected and key not in pairs, "unexpected or duplicate record place")
        slot, s = expected[key]
        check(p["slot"] == slot and all(p[k] == s[k] for k in ("item", "count", "entity")),
              "record does not match the live cell or item entity")
        need(valid_hash(p["record"], 16), "missing record hash")
        if capture is not None:
            check(p["record"] == capture[key]["record"], "record hash differs on rejoin")
        pairs[key] = p
    check(pairs.keys() == expected.keys(), "missing conversion")
    return pairs


def only(items, what):
    need(items, "missing " + what)
    check(len(items) == 1, "duplicate " + what)
    return items[0]


def preflight(rows, port):
    need(len(rows) == 2 and {"port": port} in rows and {"ready": True} in rows, "wrong port or stale lab log")


class Judge:
    def __init__(self, rows, plan):
        self.rows, self.p = rows, plan
        self.checks, self.snaps, self.results, self.joins, self.bound, self.saves = [], {}, {}, {}, {}, []
        self.version = self.last_join = self.seq = self.tag = self.revision = self.ordinal = 0

    def passed(self, message):
        self.checks.append(dict(status="pass", check=message))

    def visit(self, key, cursor, seen):
        v = self.p["visits"][key]
        bot, start, end = v["bot"], v["start"], v["end"]
        check(bot > 0 and bot not in seen and cursor == start and start < end <= len(self.rows), "overlapping or stale visit")
        seen.add(bot)
        segment = self.rows[start:end]
        events, maps = [], []
        for i, row in enumerate(segment, start):
            if "lab" in row:
                # labbot's private observer. Only rows of this visit's bot; bind() reads them in their place.
                check(row.get("bot", bot) == bot and all(b["bot"] == bot for b in row.get("bots", [])),
                      "foreign labbot observation")
                continue
            if "kind" in row:
                check(row["kind"] in ("join", "capture") and row["player"] == v["entity"], "foreign carried row")
                if key not in SAVED:
                    check(row["kind"] == "join" and row["id"] == 0 and row["ok"] is False,
                          "fresh login produced saved evidence")
                need(row["ordinal"] == self.ordinal + 1, "missing or reordered reader observation")
                self.ordinal += 1
                maps.append((i, row))
                continue
            check(row["bot"] == bot, "wrong bot on log row")
            if "native" in row:
                events.append((i, row))
            elif row["event"] == "snap":
                label = row["label"]
                check(label not in self.snaps and row["entity"] == v["entity"], "stale or foreign snapshot")
                self.snaps[label] = i, row
            else:
                check(row["token"] not in self.results, "duplicate action")
                self.results[row["token"]] = i, row

        kinds = [r["native"] for _, r in events]
        if key in REFUSALS:
            # An earlier join's kiln.items retirement may be read here. Nothing else.
            check(v["phase"] == "Failed" and kinds == ["refused"] and
                  len([r for r in segment if r.get("lab") != "storage"]) == 1 and
                  events[0][1]["value"] == REFUSALS[key], "wrong refusal or login proceeded")
            self.passed(key + " refused " + REFUSALS[key])
            return end

        saved = key in SAVED
        expected = ["intent" if saved else "creator", "accepted"] if key != "A4" else []
        expected += ["in game", "leave"]
        if key != "A4":
            expected += ["lost" if key == "B1" else "kept"]
        expected += ["left"]
        check(kinds == expected, "unexpected login, save or logout phase")
        native = {r["native"]: r for _, r in events}
        entered, leave = [i for i, r in events if r["native"] in ("in game", "leave")]
        check(v["phase"] == "InGame" and 0 <= v["slot"] < 16 and v["entity"] == v["slot"] + 1 and
              native["in game"]["entity"] == v["entity"] and native["in game"]["slot"] == v["slot"],
              "wrong live player or slot")
        check(entered < v["leaving"] <= leave and native["leave"]["value"] == ("drop" if key == "B1" else "logout"),
              "wrong leave or stale leave boundary")
        for i, row in enumerate(segment, start):
            if "event" in row:
                check(entered < i < v["leaving"], "action outside the live visit")
        if saved:
            check(int(native["intent"]["value"]) == self.version, "wrong kept version")
        if key != "A4":
            check(native["accepted"]["value"] == ("saved entity" if saved else "creator"), "wrong Save2 login kind")
            if key == "B1":
                check(native["lost"]["value"] == "incomplete", "dropped save kept")
            else:
                self.version = int(native["kept"]["value"])
                check(self.version > 0, "invalid kept version")
        if not saved:
            need(any(entered < i < leave for i, _ in maps), "no observation of fresh login in game")
            self.passed(key + " fresh login" + (" and incomplete drop" if key == "B1" else ""))
            return end

        joins = [(i, m) for i, m in maps if m["kind"] == "join" and m["id"] != 0]
        need(joins, "missing saved join")
        ji, join = joins[0]
        check(all(events[1][0] < i < leave for i, _ in joins), "join read outside the accepted visit")
        check(all(m == dict(join, ordinal=m["ordinal"]) for _, m in joins), "conflicting join reads")
        check(join["id"] == join["join"] > self.last_join and join["seq"] == join["tag"] == join["revision"] == 0
              and join["left"] is False and join["join"] == v["join"], "stale or mis-scoped join")
        self.last_join = join["join"]
        self.joins[key] = ji, join
        for i, m in maps:
            if m["kind"] == "join" and m["id"] == 0:
                check(i < ji and m["ok"] is False, "stale join observation")
                continue
            check(m["ok"] is True and m["complete"] is True and m["reason"] == 0, "copy-out refused or incomplete")
            check(m["character"] == CHARACTER and m["slot"] == v["slot"] and m["join"] == self.last_join,
                  "wrong map character, player slot or join")
            need(valid_hash(m["witness"], 16), "missing witness")
            if m["kind"] == "capture":
                check(m["refused"] is False and events[1][0] < i < events[-2][0] and
                      (m["left"] is False or (m["left"] is True and i > leave)), "refused or misplaced capture")
                check(m["id"] == m["seq"] > self.seq and m["tag"] > self.tag and m["revision"] > self.revision,
                      "stale capture sequence, tag or revision")
                self.seq, self.tag, self.revision = m["seq"], m["tag"], m["revision"]
        self.passed(key + " confirmed saved entity and new join")
        return end

    def bind(self, key):
        """The kept logout's final save, from the actual request to the copy the keeper retained and the rejoin's upload.

        The game accepts a world save only while none is in progress, and publishes a save at most once, after its own
        CapturesDone (static analysis of server 27410843, REJOIN-2.md). So a request bracketed by exactly one SYNC SAVING,
        one CapturesDone of that SAVING with the bot's Save2 generation unchanged since logout, its successful WRITTEN
        and then a single final copy one generation on identify the publication the keeper copied. The leave bit of the
        capture stays evidence only. Anything that cannot be attributed this way is inconclusive."""
        v = self.p["visits"][key]
        bot, slot = v["bot"], v["slot"]
        rows = list(enumerate(self.rows[v["start"]:v["end"]], v["start"]))
        lab = [(i, r) for i, r in rows if "lab" in r]
        leave, kept_at = [only([i for i, r in rows if r.get("native") == n], n) for n in ("leave", "kept")]
        fi, fin = only([(i, r) for i, r in lab if r["lab"] == "final"], "final save request")
        check(fin["slot"] == slot and leave < fi < kept_at, "final request of another slot or outside the logout")
        need(fin["keep"] is True and fin["fin"] is True and fin["call"] is True and fin["ok"] is True and
             fin["status"] is True, "final save request not issued")
        need(fin["accepted"] == 1 and fin["refused"] == 0, "final save request not accepted on its own")
        need(fin["gen_ok"] is True and fin["handle_ok"] is True, "no Save2 generation at logout")
        # 1. The request's own SAVING: the only kiln.saves event inside the bracket, delivered inside the request.
        bracket = [(i, r) for i, r in self.saves if fin["from"] < r["seq"] <= fin["to"]]
        need(len(bracket) == 1 and fin["to"] == fin["from"] + 1 and bracket[0][1]["type"] == "saving" and
             bracket[0][1]["flags"] & 1, "no single attributable accepted save")
        si, saving = bracket[0]
        s, rev = saving["seq"], saving["revision"]
        need(s > 0 and rev > 0 and leave < si < fi, "accepted save outside its request")
        # 2. The copy the keeper retained: the last after the request. Every copy after it must be that one publication.
        copies = [(i, r) for i, r in lab if r["lab"] == "copy" and i > fi]
        need(copies, "no copy after the final request")
        ci, copy = copies[-1]
        need(all(r["ok"] is True and r["final"] is True and valid_hash(r.get("digest"), 16) and
                 all(r[k] == copy[k] for k in ("version", "generation", "digest", "bytes")) for _, r in copies),
             "no single final publication after the request")
        # 3. One CapturesDone of this SAVING before it, the slot not yet published since logout.
        bounds = [(i, r) for i, r in lab if r["lab"] == "boundary" and fi < i < ci]
        need(len(bounds) == 1, "no single capture boundary between request and copy")
        bi, boundary = bounds[0]
        need(boundary["saving"] == s and boundary["revision"] == rev and boundary["cancelled"] is False and
             boundary["unwinding"] is False, "capture boundary of another save")
        me = only([b for b in boundary["bots"] if b["bot"] == bot], "bot at the capture boundary")
        need(me["slot"] == slot and me["read"] is True and me["handle_ok"] is True, "Save2 slot unreadable at the boundary")
        need(me["generation"] == fin["gen0"] and copies[0][0] > bi, "slot published between logout and the final capture")
        # 4. Its successful write before the copy, no other save accepted in between, exactly one publication.
        writes = [(i, r) for i, r in self.saves if r["type"] in ("written", "failed") and r["save"] == s]
        need(len(writes) == 1 and writes[0][1]["type"] == "written" and writes[0][1]["result"] == 0 and
             writes[0][1]["revision"] == rev and writes[0][1]["world"] == saving["world"] and bi < writes[0][0] < ci,
             "no successful write of the final save before its copy")
        need(not [r for i, r in self.saves if r["type"] == "saving" and fi < i < ci], "another save accepted before the copy")
        need(copy["generation"] == fin["gen0"] + 1, "the copy is not the single publication after logout")
        # 5. Kept: exactly that copy, acknowledged, the record released.
        ki, kept = only([(i, r) for i, r in lab if r["lab"] == "kept"], "kept observation")
        native = self.rows[kept_at]
        check(ci < ki and kept["slot"] == slot and kept["final"] is True and
              all(kept[k] == copy[k] for k in ("version", "generation", "digest", "bytes")) and
              int(native["value"]) == kept["version"] and native["generation"] == kept["generation"],
              "kept save is not the final copy")
        need(kept["acked"] is True and kept["confirmed"] is True and kept["logged_out"] is True, "kept without ACK or release")
        bound = dict(saves=s, revision=rev, kept=kept)
        if key in SAVED:
            # 6. The carried capture of that same save, and the join's retirement before the slot is reused.
            caps = [(i, r) for i, r in rows if r.get("kind") == "capture" and r.get("saves") == s]
            need(len(caps) == 1 and fi < caps[0][0] < ci, "no single capture of the final save")
            check(caps[0][1]["revision"] == rev, "capture revision differs from its save")
            bound["capture"] = caps[0]
            join = self.joins[key][1]["join"]
            gone = [i for i, r in enumerate(self.rows) if r.get("lab") == "storage" and r["type"] == "left" and
                    r["slot"] == slot and r["join"] == join]
            need(len(gone) == 1 and fi < gone[0] < v["end"] and self.rows[gone[0]]["player"] == v["entity"],
                 "old join not retired before the slot was reused")
        if key != "A3":
            # 7. The next visit uploaded exactly the kept save.
            w = self.p["visits"][VISITS[VISITS.index(key) + 1]]
            later = list(enumerate(self.rows[w["start"]:w["end"]], w["start"]))
            ui, sent = only([(i, r) for i, r in later if r.get("lab") == "sent"], "upload of the kept save")
            check(sent["sent"] is True and ui < only([i for i, r in later if r.get("native") == "in game"], "rejoin") and
                  all(sent[k] == kept[k] for k in ("version", "digest", "bytes")), "rejoin did not upload the kept save")
        self.passed(f"{key} final request, save {s}, capture boundary, write, one publication, kept copy" +
                    (", retirement" if key in SAVED else "") + (" and rejoin upload" if key != "A3" else "") + " bound")
        return bound

    def action(self, n, command, key, optional=False):
        v = self.p["visits"][key]
        a = self.p["actions"][n]
        i, row = self.results["t%d" % (n + 1)]
        check(a["command"] == command and row["token"] == a["token"] and row["event"] == command.split()[0]
              and a["bot"] == row["bot"] == v["bot"] and v["start"] <= a["start"] <= i < v["leaving"]
              and (row["ok"] is True or (optional and row["ok"] is False)),
              "wrong action, result or visit")
        return i, row

    def cycle(self, n, action, at, rebuilt):
        key, following = "A%d" % n, "A%d" % (n + 1)
        v = self.p["visits"][key]
        i, save = self.action(action, "save", key)
        m = self.p["marks"]["s%d" % n]
        snapshot = self.snaps["s1-live" if n == 1 else "j2-after-take"][0]
        check(snapshot < m <= self.p["actions"][action]["start"] <= i, "save boundary precedes snapshot")
        caps = [(j, row) for j, row in enumerate(self.rows[snapshot:v["end"]], snapshot) if row.get("kind") == "capture"]
        explicit = only([r for j, r in caps if self.p["actions"][action]["start"] <= j < i and r["revision"] == save["revision"]], "save capture")
        leave = next(j for j in range(v["leaving"], v["end"]) if self.rows[j].get("native") == "leave")
        kept = next(j for j in range(leave, v["end"]) if self.rows[j].get("native") == "kept")
        fj, final = self.bound[key]["capture"]  # bound to the final request's own save, its leave bit either value
        check(leave < fj < kept and explicit["left"] is False and 0 < explicit["saves"] != final["saves"] and
              caps[-1][1] == final, "wrong logout capture")
        self.checks.append(dict(status="observed", check=f"{key} final capture leave bit {'set' if final['left'] else 'clear'}"))
        pairs = verify_pairs(explicit, at)
        for _, cap in caps:
            check(cap["witness"] == explicit["witness"] and verify_pairs(cap, at) == pairs,
                  "save and logout records or witness differ")
        ji, join = self.joins[following]
        check(ji < self.snaps["j%d-live" % (n + 1)][0] and join["witness"] == final["witness"],
              "rebuilt snapshot precedes join or has another witness")
        verify_pairs(join, rebuilt, pairs)
        self.passed(f"Save {n}, logout and saved rejoin agree on every record and witness")
        return explicit["witness"], pairs

    def run(self):
        p = self.p
        if p.get("failure") == "mismatch":
            raise Mismatch("live observations disagree")
        need(p["version"] == 6 and not p.get("failure") and not p.get("cleanup_failed"), "unfinished scenario")
        need(all(valid_hash(p["build"][k], 40 if k in ("commit", "pair") else 64)
                 for k in ("commit", "patch", "archive", "stamp", "pair", "pair_archive")), "missing build identity")
        preflight(self.rows[:2], p["port"])
        # labbot reads every kiln.saves event once, in order, from the first: a gap could hide a competing save.
        self.saves = [(i, r) for i, r in enumerate(self.rows) if r.get("lab") == "saves"]
        last = 0
        for _, r in self.saves:
            need(r["after"] == last and r["seq"] == last + 1, "gap in the kiln.saves events")
            last = r["seq"]
        need(not any(r.get("lab") == "storage" and r["type"] != "left" for r in self.rows), "gap in the kiln.items events")
        cursor, seen = 2, set()
        for key in VISITS:
            cursor = self.visit(key, cursor, seen)
        # Only a late kiln.items retirement of an unsaved visit's join (B1's drop) may follow the last refusal.
        check(all(r.get("lab") == "storage" for r in self.rows[cursor:]), "unscoped trailing evidence")
        for key in KEPT:
            self.bound[key] = self.bind(key)
        start, equipped, first, second, after, third = [
            self.snaps[k] for k in ("a1-start", "a1-backpack", "s1-live", "j2-live", "j2-after-take", "j3-live")]
        check(self.joins["A1"][0] < start[0] < equipped[0] < first[0] < p["visits"]["A1"]["leaving"]
              and second[0] < after[0] < p["visits"]["A2"]["leaving"] and third[0] < p["visits"]["A3"]["leaving"],
              "snapshot order")
        shape = page_layout(start[1], equipped[1])
        seed, _ = inventory(start[1], (shape[0], 0))
        verify_pairs(self.joins["A1"][1], seed)
        (a, ar), (b, br), (c, cr), (d, dr) = [inventory(row, shape) for _, row in (first, second, after, third)]
        check(contents(a) == contents(b) and contents(c) == contents(d) and ar == br == cr == dr,
              "rebuilt contents or references differ")

        # Only equipping the backpack adds pages here. Keep the count of even empty equipment and currency
        # pages across visits, and the exact layout within each visit while the backpack state is unchanged.
        def other_pages(row):
            return Counter(p["category"] for p in row["inventories"] if p["category"] != "Generic")

        others = other_pages(start[1])
        fixed = {}
        for _, row in self.snaps.values():
            check(other_pages(row) == others, "different non-Generic inventory pages")
            check(fixed.setdefault((row["bot"], "Backpack" in row["selected"]), page_set(row)) == page_set(row),
                  "pages changed within a visit")

        def given(role, idx=0):
            i, snap = self.snaps[f"given-{role}-{idx}"]
            check(start[0] < i < first[0], "give outside setup")
            inventory(snap, shape if role != "backpack" or "Backpack" in snap["selected"] else (shape[0], 0))
            slot = p["roles"][role][idx]
            s = only([s for s in snap["slots"] if s["slot"] == slot and not s["empty"]], "given item")
            check(s["count"] == {"logs": 37, "arrows": 20}.get(role, 1), "wrong give count")
            return i, s

        def locate(role, idx=0):
            _, s = given(role, idx)
            return only([k for k, t in a.items() if matches(t, s)], "live " + role)

        save = 0
        for role, idx, where in (("backpack", 0, "Backpack"), ("ring", 0, "Ring0"), ("ring", 1, "Ring1"),
                                 ("helmet", 0, "ArmourHead"), ("bow", 0, "RangedWeapon"), ("arrows", 0, "Arrow")):
            gi, s = given(role, idx)
            if self.rows[gi]["selected"].get(where) != s["slot"]:
                ai, equip = self.action(save, f"equip {s['slot']} {where}", "A1", optional=where == "Arrow")
                check(gi < p["actions"][save]["start"] <= ai < first[0], "wrong equip order")
                save += 1
                if not equip["ok"]:
                    self.checks.append(dict(status="observed", check="Optional arrow selection refused"))
                    continue
                check(equip["item"] == s["item"], "wrong equipped item")
            pos = ar[where] if where in REFS else ("worn", OWNED.index(where))
            check(matches(s, a[pos]) and (s["entity"] or where == "Arrow"), "selected equipment or reference mismatch")
            if where == "Arrow":
                self.passed("Selected arrows also point into the inventory")
        rings = [a["worn", k] for k in (10, 11)]
        swords = [locate("sword", k) for k in range(2)]
        check(rings[0]["item"] == rings[1]["item"] and swords[0] != swords[1] and
              all(k[0] == "main" and a[k]["entity"] for k in swords) and a[swords[0]]["item"] == a[swords[1]]["item"],
              "missing equivalent rings or distinct inventory twins")
        ci, craft = given("craft")
        mi, before = self.snaps["before-move"]
        li, _ = given("logs")
        prior, _ = inventory(before, shape)
        origin = only([k for k, s in prior.items() if s["slot"] == craft["slot"]], "backpack source")
        target = locate("craft")
        check(ci < mi < li and craft["entity"] and matches(prior[origin], craft) and target[0] == "extra" and
              not a[locate("logs")]["entity"], "missing backpack item or plain stack")
        if origin[0] != "extra":
            dest = a[target]["slot"]
            free = [s["slot"] for s in backpack_cells(before) if s["empty"]]
            ai, move = self.action(save, f"move {craft['slot']} {dest}", "A1")
            check(origin[0] == "main" and free and free[0] == dest and mi < p["actions"][save]["start"] <= ai < li and
                  move["done"] == 1 and move["to"] == dest and move["serial"] == craft["ref"]["serial"] and
                  all(move[k] == craft[k] for k in ("slot", "item", "entity")), "wrong backpack move")
            save += 1
        else:
            check(origin == target and craft["slot"] == a[target]["slot"], "backpack cell changed without a move")
        self.passed("Distinct worn and main twins, selected bow, backpack and plain stack")
        target = swords[0]
        ti, take = self.action(save + 1, "take " + b[target]["slot"], "A2")
        check(second[0] < p["actions"][save + 1]["start"] <= ti < after[0] and take["done"] == 1 and
              all(take[k] == b[target][k] for k in ("slot", "item", "entity")) and
              take["serial"] == b[target]["ref"]["serial"] and
              {k: s for k, s in b.items() if k != target} == c and target not in d, "take changed the wrong cell")
        check(len(self.results) == len(p["actions"]) == save + 3, "extra action")
        w1, first_pairs = self.cycle(1, save, a, b)
        w2, second_pairs = self.cycle(2, save + 2, c, d)
        check(w1 != w2, "witness unchanged after removal")
        self.passed("Only the chosen twin disappeared and its cell stayed empty")
        # A repeated capture before removal or on the last visit includes plain stacks skipped by join.
        for key, end, live, witness, pairs in (("A2", p["actions"][save + 1]["start"], b, w1, first_pairs),
                                               ("A3", p["visits"]["A3"]["end"], d, w2, second_pairs)):
            repeated = [r for r in self.rows[p["visits"][key]["start"]:end] if r.get("kind") == "capture"]
            if key == "A3":
                final = self.bound["A3"]["capture"][1]
                check(repeated[-1] == final, "capture after last logout")
                self.checks.append(dict(status="observed",
                                        check=f"A3 final capture leave bit {'set' if final['left'] else 'clear'}"))
            for row in repeated:
                check(row["witness"] == witness, "repeated capture changed the witness")
                verify_pairs(row, live, pairs)
        self.passed("Seed join and final logout agree with their independent snapshots")


def judge(rows, plan):
    j = Judge(rows, plan)
    try:
        j.run()
        return 0, j.checks
    except Mismatch as e:
        j.checks.append(dict(status="fail", check=str(e)))
        return 1, j.checks
    except (Missing, KeyError, TypeError, IndexError, ValueError, AttributeError, StopIteration) as e:
        j.checks.append(dict(status="inconclusive", check=str(e) if isinstance(e, Missing) else "incomplete evidence"))
        return 2, j.checks


def write_verdict(out, rows, plan):
    code, checks = judge(rows, plan)
    label = ("pass", "fail", "inconclusive")[code]
    (out / "verdict.json").write_text(json.dumps(dict(verdict=label, exit=code, checks=checks), indent=2) + "\n")
    md = [f"# Carried lab {label}", "", "Evaluation of the supplied synthetic lab evidence.", ""]
    md.extend("- **{status}** {check}".format(**c) for c in checks)
    (out / "VERDICT.md").write_text("\n".join(md) + "\n")
    print(md[0], md[-1], sep="\n")
    return code


def deployment(args):
    root, port = args.server_dir, args.port
    need(root and root.is_absolute() and root.resolve(strict=True) == root and
         re.fullmatch(r"v1-carry-[a-z0-9]+(?:-[a-z0-9]+)*", root.name) and port and 0 < port <= 65535, "missing private lab")
    # lab.sh new supplies this name and private save directory. Only the loopback lab transport is used.
    cfg = json.loads((root / "enshrouded_server.json").read_text())
    need(cfg["name"] == "Kiln lab " + root.name and cfg["saveDirectory"] == "./savegame" and
         cfg["queryPort"] != port, "wrong lab or port")
    kiln = root / "kiln"
    settings = json.loads((kiln / "kiln.json").read_text())
    need(settings.get("server", {}).get("policy", settings.get("policy")) == "any" and
         json.loads((kiln / "config/network.json").read_text())["labPort"] == port, "wrong lab policy or transport")
    held = kiln / "config/server-characters.json"
    need(not held.exists() or json.loads(held.read_text()).get("enabled") is False, "server characters must be off")
    need({p.name for p in (kiln / "mods").iterdir() if p.is_dir()} == {"labbot-test", "carried-lab-test"},
         "unexpected lab mods")
    parts = json.loads((kiln / "sigdb/server.parts.json").read_text())
    need(parts == dict(format=1, side="server", files=sorted(p.name for p in (kiln / "sigdb/server.d").glob("*.json"))),
         "different server parts")
    build = instrumented(root, args.commit, args.patch_sha256, args.stamp_sha256, args.pair_commit, args.pair_sha256)
    need(build["archive"] == args.archive_sha256, "wrong archive")
    return build


def live(args):
    root, port, out = args.server_dir, args.port, args.out
    build = deployment(args)
    if args.check_deployment:
        print("Private lab deployment matches the pinned build")
        return 0
    need(out and out.is_absolute() and out.resolve() == out and root not in out.parents and
         not out.exists(), "use a fresh private output outside the server")
    out.mkdir(mode=0o700)
    log = KilnLog(root / "kiln/logs/kiln.log")
    plan = prepare(port, build)
    sys.path.insert(0, str(HERE))
    import labbot
    try:
        log.wait(0, ready=True)
        log.wait(0, port=port)
        preflight(log.rows, port)
        with labbot.Lab(port, name="carried-lab") as lab:
            sc = Scenario(lab, log, plan, labbot)
            try:
                sc.run()
            finally:
                sc.cleanup()
        time.sleep(1)
        log.mark()
        need(not log.rest, "partial final log line")
    except Mismatch:
        plan["failure"] = "mismatch"
    except Exception as exc:
        # Never persist free-form server or peer errors, which can include identity or payload.
        plan["failure"] = type(exc).__name__
        if isinstance(exc, Missing):
            print(str(exc), file=sys.stderr)
    with (out / "lines.log").open("x") as f:
        for row in log.rows:
            print(json.dumps(row, separators=(",", ":")), file=f)
    (out / "plan.json").write_text(json.dumps(plan, indent=2) + "\n")
    return write_verdict(out, log.rows, plan)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__)
    mode = ap.add_mutually_exclusive_group()
    mode.add_argument("--judge", type=Path, metavar="DIR")
    mode.add_argument("--check-deployment", action="store_true", help="verify the staged lab without connecting")
    ap.add_argument("--server-dir", type=Path)
    ap.add_argument("--port", type=int)
    ap.add_argument("--out", type=Path)
    ap.add_argument("--commit")
    ap.add_argument("--archive-sha256")
    ap.add_argument("--patch-sha256")
    ap.add_argument("--stamp-sha256")
    ap.add_argument("--pair-commit")
    ap.add_argument("--pair-sha256")
    args = ap.parse_args(argv)
    try:
        if args.judge:
            try:
                rows = [json.loads(s) for s in (args.judge / "lines.log").read_text().splitlines()]
                plan = json.loads((args.judge / "plan.json").read_text())
            except (OSError, ValueError):
                rows, plan = [], {}  # replace any earlier pass with an inconclusive verdict
            return write_verdict(args.judge, rows, plan)
        return live(args)
    except (KeyError, OSError, ValueError, TypeError, AttributeError, Missing) as exc:
        print("carried lab inconclusive", str(exc) if isinstance(exc, Missing) else type(exc).__name__, file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
