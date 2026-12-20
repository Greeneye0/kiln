#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Lab driver and judge: kiln.items' carried pairs over a real save and a saved rejoin of one synthetic lab bot.

What it shows (docs/re/player-storage.md "Carried pairs", docs/re/labbot.md "Saved rejoins"): at a capture, each live
item of the bot maps to one record place (worn ordinal, main or backpack position) and to its own live item entity; at a
saved rejoin of the same character, each rebuilt item maps to its record place and the entity the game built, with the
join's witness and the record hashes equal place by place to the capture's. Worn twins come back ambiguous, a plain
stack comes back with no pair (missing, not ambiguous), the reference selections (ranged weapon, arrows) make no worn
pair, and a removed item is gone from the next capture and rejoin. Negative controls: a saved join with nothing kept
(missing), a dropped keeping join (incomplete), a new-character join after the kept save (stale), and fresh logins,
which never make a join map.

Needs, on a disposable lab (tools/run lab; never a live server):
  - kiln.labbot with saved rejoins (KEEP_SAVES / SAVED_CHARACTER: a verified dedicated build, characters.server)
  - the mods labbot-test (the control channel) and carried-lab-test (/cl, lab bots only)
  - a lab build whose Kiln.Saves logs the carried maps its normal readers take ("carried-lab: {"kind": ...}" lines; a
    private, lab-only patch kept with the lab's report, never in the repository or a release), identified by
    kiln/host/Kiln.Saves.LabInstrumented.txt next to the Kiln.Saves.dll it names
Run as the lab driver (KILN_LAB_PORT, KILN_LAB_DIR, KILN_LAB_OUT set by tools/run lab):
    python3 -I tools/labbot/verify_carried_rejoin.py
Judge a finished run again, offline (the lines and plan it wrote):
    python3 -I tools/labbot/verify_carried_rejoin.py --judge OUT_DIR
Writes to the output directory: lines.log (kiln.log's labbot, carried and carried-lab lines, ids redacted), plan.json
(the steps, bots, snapshots and markers), verdict.json and VERDICT.md. Exit 0 = every check passed, 1 = a check failed,
2 = a prerequisite is missing or the evidence is incomplete (nothing contradicted, nothing proven).
Only synthetic data of the lab's own bots: no character id, account, bytes or player data is written anywhere.
"""
import argparse
import collections
import hashlib
import json
import os
import re
import sys
import time
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))
EXIT_PASS, EXIT_FAIL, EXIT_INCONCLUSIVE = 0, 1, 2
NAMES = {"never": "CL Never", "alder": "CL Alder", "birch": "CL Birch"}
ITEMS = {"backpack": "Backpack_T1", "ring": "Ring_T1_Ring_of_Health", "helmet": "Armor_T1_Warrior_DPS_Helmet",
         "bow": "Weapon_T1_2H_Bow_01", "arrows": "Ammo_T1_Arrow_Flare_lvl10", "sword": "Weapon_T1_1H_Sword_01",
         "craft": "Weapon_T1_1H_Sword_Craft", "logs": "Material_T1_Wood_Logs"}
STAMP = "kiln/host/Kiln.Saves.LabInstrumented.txt"
RELEVANT = ("carried-lab: ", "carried-lab-test", "labbot: ", "carried: ")
WORN_CATEGORIES = ("Equipment", "Customization")
REFERENCE_SLOTS = ("RangedWeapon", "Arrow", "Spell", "FishingBait")  # references into Generic pages, not owned records

# ---------------------------------------------------------------------------------------------- log lines ---------
_GUID = re.compile(r"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")
_HEX16 = re.compile(r"\b[0-9a-fA-F]{16}\b")


def redact(line):
    """A kiln.log line without character ids or accounts (the carried-lab JSON holds only hashes and entity numbers)."""
    line = _GUID.sub("<guid>", line)
    return line if "carried-lab: " in line else _HEX16.sub("<hex16>", line)


def digest(character):
    """The 8-hex digest the lab build logs for a character id: SHA-256 of .NET Guid.ToByteArray() (uuid bytes_le)."""
    return hashlib.sha256(uuid.UUID(str(character)).bytes_le).hexdigest()[:8]


def cl_json(line):
    """The JSON object of a carried-lab line (a map: "kind"; a /cl outcome or snapshot: "event"), else None."""
    k = line.find("carried-lab: ")
    if k < 0:
        return None
    try:
        o = json.loads(line[k + len("carried-lab: "):].strip())
    except ValueError:
        return None
    return o if isinstance(o, dict) else None


_PHASE = re.compile(r"labbot: bot (\d+) '([^']*)' (\w+) -> (\w+)")
_REFUSED = re.compile(r"labbot: bot (\d+) '([^']*)': saved character refused \((\w+)\)")
_KEPT = re.compile(r"labbot: bot (\d+) '([^']*)' kept its final save for a saved rejoin: version (\d+)")
_KEEPS_NO = re.compile(r"labbot: bot (\d+) '([^']*)' keeps no saved character \((\w+)\)")
_KEEP_JOIN = re.compile(r"labbot: bot (\d+) '([^']*)' is (?:its kept character \(save version (\d+)|a new character)")
_CARRIED = re.compile(r"carried: (.*?) in game.*; join pairs (none|\d+)")


class KilnLog:
    """This lab's kiln.log read as it grows: its relevant lines, redacted, numbered from the file's start."""

    def __init__(self, path):
        self.path, self.pos, self.rest, self.lines = path, 0, b"", []

    def poll(self):
        try:
            size = os.path.getsize(self.path)
            if size < self.pos:  # rolled over: read the new file from its start
                self.pos, self.rest = 0, b""
            with open(self.path, "rb") as f:
                f.seek(self.pos)
                data = f.read()
        except OSError:
            return
        self.pos += len(data)
        *full, self.rest = (self.rest + data).split(b"\n")
        for raw in full:
            s = raw.decode("utf-8", "replace").rstrip("\r")
            if any(k in s for k in RELEVANT):
                self.lines.append(redact(s))

    def mark(self):
        self.poll()
        return len(self.lines)

    def wait(self, pred, since, timeout, what):
        end = time.time() + timeout
        while True:
            self.poll()
            for i in range(since, len(self.lines)):
                r = pred(self.lines[i])
                if r:
                    return i, r
            if time.time() > end:
                raise StepError(f"no {what} in kiln.log within {timeout:.0f} s")
            time.sleep(0.25)


class StepError(Exception):
    pass


def event_is(event, **match):
    def pred(line):
        o = cl_json(line)
        if o is None or o.get("event") != event or any(o.get(k) != v for k, v in match.items()):
            return None
        return o
    return pred


def map_is(kind, player, ok=True):
    def pred(line):
        o = cl_json(line)
        if o is None or o.get("kind") != kind or bool(o.get("ok")) != ok or (player is not None and o.get("player") != player):
            return None
        return o
    return pred


# ---------------------------------------------------------------------------------------------- the scenario ------
class Scenario:
    """The steps on the lab, in order. Each records what it did in the plan; the judge decides from kiln.log alone."""

    def __init__(self, lab, log, plan, labbot):
        self.lab, self.log, self.plan, self.lb = lab, log, plan, labbot
        self.live = []
        self.tokens = 0

    # ---- recording ----
    def step(self, what, fn, *args, optional=False):
        rec = {"step": what, "ok": False}
        if optional:
            rec["optional"] = True  # reported; the coverage check says whether what it adds is still covered
        self.plan["steps"].append(rec)
        try:
            r = fn(*args)
            rec["ok"] = True
            return r
        except Exception as e:  # noqa: BLE001  (recorded: the judge reports an incomplete run, the outputs still get written)
            rec["error"] = str(e) if isinstance(e, (StepError, self.lb.LabBotError)) else f"{type(e).__name__}: {e}"
            print(f"carried-lab: step '{what}' did not complete: {e}", flush=True)
            return None

    def mark(self, name):
        self.plan["marks"][name] = self.log.mark()

    # ---- bots ----
    def join(self, key, name, keep=False, saved=False, expect_refused=False):
        rec = {"key": key, "name": name, "keep": bool(keep or saved), "saved": bool(saved), "start": self.log.mark()}
        self.plan["bots"][key] = rec
        b = self.lab.join(name, keep=keep, saved=saved)
        rec["id"] = b.id
        try:
            i = b.wait_ready(timeout=150)
        except self.lb.LabBotError as e:
            i = b.info()
            rec.update(phase=i["phase"], reason=i["reason"], end=self.log.mark())
            if expect_refused:
                return b
            raise StepError(f"{name} did not come in game: {e}") from e
        rec.update(phase="InGame", entity=i["entity"], digest=digest(i["character"]), reason=i["reason"])
        self.live.append(b)
        if expect_refused:
            raise StepError(f"{name}: a join that must be refused came in game ({i['reason']})")
        return b

    def leave(self, key, b, drop=False):
        rec = self.plan["bots"][key]
        b.leave(drop=drop, timeout=90)
        if b in self.live:
            self.live.remove(b)
        if rec["keep"]:  # a keeping join is decided when it ends: kept, or the reason it is not
            def outcome(line):
                m = _KEPT.search(line) or _KEEPS_NO.search(line)
                return m is not None and m.group(1) == str(b.id)
            self.log.wait(outcome, rec["start"], 60, f"labbot's kept outcome for bot {b.id}")
        rec["end"] = self.log.mark()
        return True

    def cleanup(self):
        for b in list(self.live):
            try:
                b.leave(timeout=60)
            except self.lb.LabBotError:
                pass
        self.live.clear()

    # ---- /cl ----
    def cl(self, bot, line):
        rep = bot.command("cl " + line)
        out = " | ".join(rep.get("output") or [])
        if not rep.get("found") or rep.get("denied") or rep.get("error") or "refused" in out or "failed" in out:
            raise StepError(f"cl {line}: {rep.get('error') or out or 'no answer'}")
        return out

    def snap(self, bot, label):
        m = self.log.mark()
        self.cl(bot, f"snap {label}")
        i, o = self.log.wait(event_is("snap", label=label), m, 20, f"snapshot {label}")
        self.plan["snaps"][label] = i
        return o

    def act(self, bot, command, timeout=45):
        self.tokens += 1
        token = f"t{self.tokens}"
        m = self.log.mark()
        self.cl(bot, f"{command} {token}")
        event = command.split()[0]
        i, o = self.log.wait(event_is(event, token=token), m, timeout, f"the outcome of cl {command}")
        self.plan["actions"].append({"command": command, "token": token, "line": i, "ok": bool(o.get("ok"))})
        if not o.get("ok"):
            raise StepError(f"cl {command}: {o.get('message') or o.get('error') or 'not ok'}")
        return o

    # ---- items ----
    def give(self, bot, role, count=1):
        before = {s["slot"] for s in bot.inventory()}
        bot.give(ITEMS[role], count)
        new = [s["slot"] for s in bot.inventory() if s["slot"] not in before]
        if not new:
            raise StepError(f"giving {ITEMS[role]} filled no new slot")
        snap = self.snap(bot, f"given-{role}")
        slots = {s["slot"]: s for s in snap["slots"]}
        got = [slots[h] for h in new if h in slots]
        self.plan["roles"][role] = [{"entity": s.get("entity", 0), "item": s.get("item"), "count": s.get("count")} for s in got]
        return [s["slot"] for s in got]

    def equip(self, bot, slot, where, role):
        o = self.act(bot, f"equip {slot} {where}")
        self.plan.setdefault("equipped", {})[where] = role  # what the driver selected where (the judge's references)
        return o

    # ---- the run ----
    def run(self):
        P, S = self.plan, self.step
        # N1: a saved join of a character no keeping join played (missing): refused at once, never a new character
        S("N1 saved join with nothing kept (missing)", self.join, "N1", NAMES["never"], False, True, True)

        # A1: a fresh keeping join: a new character (no join map), its saves kept in memory
        a1 = S("A1 fresh keeping join", self.join, "A1", NAMES["alder"], True)
        if a1 is None:
            return
        S("A1 stays (the join reads run)", a1.stay, 8)
        S("A1 snapshot before the backpack", self.snap, a1, "a1-start")
        bp = S("give the backpack", self.give, a1, "backpack")
        if bp:
            S("equip the backpack", self.equip, a1, bp[0], "Backpack", "backpack")
        S("A1 snapshot with the backpack", self.snap, a1, "a1-backpack")
        rings = S("give two equal rings", self.give, a1, "ring", 2)
        if rings and len(rings) >= 2:
            S("equip ring 1 (Ring0)", self.equip, a1, rings[0], "Ring0", "ring")
            S("equip ring 2 (Ring1)", self.equip, a1, rings[1], "Ring1", "ring")
        helmet = S("give the helmet", self.give, a1, "helmet")
        if helmet:
            S("equip the helmet (ArmourHead)", self.equip, a1, helmet[0], "ArmourHead", "helmet")
        bow = S("give the bow", self.give, a1, "bow")
        if bow:
            S("select the bow (RangedWeapon, a reference)", self.equip, a1, bow[0], "RangedWeapon", "bow")
        arrows = S("give 20 arrows", self.give, a1, "arrows", 20)
        if arrows:
            S("select the arrows (Arrow, a reference)", self.equip, a1, arrows[0], "Arrow", "arrows", optional=True)
        S("give two equal swords (inventory twins)", self.give, a1, "sword", 2)
        craft = S("give the craft sword", self.give, a1, "craft")
        if craft:
            S("put the craft sword in the backpack", self.into_backpack, a1, craft[0])
        S("give 37 logs (a plain stack)", self.give, a1, "logs", 37)
        S("A1 snapshot at the save", self.snap, a1, "s1-live")
        self.mark("s1-save")
        S("save s1", self.act, a1, "save", 90)
        S("capture of A1 after save s1", self.log.wait, map_is("capture", P["bots"]["A1"].get("entity")), P["marks"]["s1-save"], 60,
          "capture map of A1 after save s1")
        if not S("A1 logs out (its final save is kept)", self.leave, "A1", a1):
            return

        # A2: the saved rejoin of the kept character; then one sword twin is taken and the character saved again
        a2 = S("A2 saved rejoin", self.join, "A2", NAMES["alder"], False, True)
        if a2 is None:
            return
        S("join map of A2", self.log.wait, map_is("join", P["bots"]["A2"]["entity"]), P["bots"]["A2"]["start"], 90, "join map of A2")
        j2 = S("A2 snapshot after the rejoin", self.snap, a2, "j2-live")
        if j2:
            S("take one sword twin", self.take_twin, a2, j2)
        S("A2 snapshot after the take", self.snap, a2, "j2-after-take")
        self.mark("s2-save")
        S("save s2", self.act, a2, "save", 90)
        S("capture of A2 after save s2", self.log.wait, map_is("capture", P["bots"]["A2"]["entity"]), P["marks"]["s2-save"], 60,
          "capture map of A2 after save s2")
        if not S("A2 logs out (its final save is kept)", self.leave, "A2", a2):
            return

        # A3: the second saved rejoin (after the removal)
        a3 = S("A3 saved rejoin", self.join, "A3", NAMES["alder"], False, True)
        if a3 is not None:
            S("join map of A3", self.log.wait, map_is("join", P["bots"]["A3"]["entity"]), P["bots"]["A3"]["start"], 90, "join map of A3")
            S("A3 snapshot after the rejoin", self.snap, a3, "j3-live")
            S("A3 logs out", self.leave, "A3", a3)

        # B: a keeping join that drops (incomplete), then its saved join is refused
        b1 = S("B1 keeping join", self.join, "B1", NAMES["birch"], True)
        if b1 is not None:
            S("B1 stays", b1.stay, 5)
            S("B1 drops (no confirmed final save)", self.leave, "B1", b1, True)
        S("B2 saved join after a drop (incomplete)", self.join, "B2", NAMES["birch"], False, True, True)

        # A4: an ordinary (new-character) join after the kept save makes it stale; A5's saved join is refused
        a4 = S("A4 fresh ordinary join", self.join, "A4", NAMES["alder"])
        if a4 is not None:
            S("A4 stays (the join reads run)", a4.stay, 8)
            S("A4 logs out", self.leave, "A4", a4)
        S("A5 saved join after a fresh join (stale)", self.join, "A5", NAMES["alder"], False, True, True)

    def into_backpack(self, bot, slot):
        start, now = self.log.lines[self.plan["snaps"]["a1-start"]], self.log.lines[self.plan["snaps"]["a1-backpack"]]
        links = backpack_links(cl_json(start), cl_json(now))
        if not links:
            raise StepError("no backpack slots appeared with the backpack")
        snap = self.snap(bot, "before-craft-move")
        here = {s["slot"]: s for s in snap["slots"]}
        if here.get(slot, {}).get("link") in links:
            return "already in the backpack"
        free = [s["slot"] for s in snap["slots"] if s.get("empty") and s.get("category") == "Generic" and s.get("link") in links]
        if not free:
            raise StepError("no empty backpack slot")
        return self.act(bot, f"move {slot} {free[0]}")

    def take_twin(self, bot, j2):
        """Takes the item the join built from the first sword twin's record (kiln.items' own pair: the capture pair of
        the twin's entity, the join pair at that place)."""
        P = self.plan
        swords = [r["entity"] for r in P["roles"].get("sword", []) if r.get("entity")]
        a1, a2 = P["bots"]["A1"], P["bots"]["A2"]
        caps = [cl_json(ln) for ln in self.log.lines[a1["start"]:a1.get("end", len(self.log.lines))]]
        caps = [o for o in caps if o and o.get("kind") == "capture" and o.get("ok") and o.get("player") == a1.get("entity")]
        joins = [cl_json(ln) for ln in self.log.lines[a2["start"]:]]
        joins = [o for o in joins if o and o.get("kind") == "join" and o.get("ok") and o.get("player") == a2.get("entity")]
        if not swords or not caps or not joins:
            raise StepError("no sword twin, capture or join map to choose the item from")
        place = next(((p["place"], p["index"]) for p in caps[-1]["pairs"] if p["entity"] == swords[0]), None)
        built = next((p["entity"] for p in joins[0]["pairs"] if (p["place"], p["index"]) == place), None)
        slot = next((s for s in j2["slots"] if not s.get("empty") and built and s.get("entity") == built), None)
        if slot is None:
            raise StepError("the join built no item at the sword twin's place")
        P["removed"] = {"entity": built, "place": list(place), "position": [slot["link"], slot["index"]], "item": slot["item"]}
        return self.act(bot, f"take {slot['slot']}")


# ---------------------------------------------------------------------------------------------- the judge ---------
def backpack_links(before, after):
    """The inventory links that appeared with the backpack: observed, never assumed (the snapshots before and after)."""
    if not before or not after:
        return set()
    old = {s.get("link") for s in before.get("slots", [])}
    return {s.get("link") for s in after.get("slots", []) if s.get("category") == "Generic" and s.get("link") not in old}


def place_of(slot, bp_links):
    c = slot.get("category")
    if c in WORN_CATEGORIES:
        return "worn"
    if c == "Generic":
        return "extra" if slot.get("link") in bp_links else "main"
    return None


def owned_slots(snap):
    """Filled slots, one per live item: an entity shown twice (a reference view) counts once, at its Generic slot."""
    by_entity, plain = {}, []
    for s in snap.get("slots", []):
        if s.get("empty"):
            continue
        e = s.get("entity") or 0
        if e == 0:
            plain.append(s)
        elif e not in by_entity or (by_entity[e].get("category") in WORN_CATEGORIES and s.get("category") == "Generic"):
            by_entity[e] = s
    return by_entity, plain


class Judge:
    def __init__(self, lines, plan):
        self.lines, self.plan = lines, plan
        self.checks = []
        self.objs = [cl_json(ln) for ln in lines]

    # ---- recording ----
    def add(self, cid, group, status, expected, observed):
        self.checks.append({"id": cid, "group": group, "status": status, "expected": expected, "observed": observed})

    def ok(self, cid, group, good, expected, observed):
        self.add(cid, group, "pass" if good else "fail", expected, observed)

    def missing(self, cid, group, expected, observed):
        self.add(cid, group, "inconclusive", expected, observed)

    # ---- evidence ----
    def seg(self, key):
        b = self.plan["bots"].get(key) or {}
        return b.get("start", 0), b.get("end", len(self.lines))

    def maps(self, kind, key, lo=None, ok=True):
        b = self.plan["bots"].get(key) or {}
        s, e = self.seg(key)
        s = s if lo is None else max(s, lo)
        return [(i, o) for i, o in enumerate(self.objs) if s <= i < e and o and o.get("kind") == kind and bool(o.get("ok")) == ok and
                (not ok or o.get("player") == b.get("entity"))]

    def snap(self, label):
        i = self.plan["snaps"].get(label)
        o = self.objs[i] if i is not None and i < len(self.objs) else None
        return o if o and o.get("event") == "snap" and o.get("label") == label else None

    def labbot(self, rx, key, group_value=None):
        b = self.plan["bots"].get(key) or {}
        out = []
        for i, ln in enumerate(self.lines):
            m = rx.search(ln)
            if m and m.group(1) == str(b.get("id")) and (group_value is None or m.group(3) == group_value):
                out.append((i, m))
        return out

    def reached(self, key, phase):
        return any(m.group(4) == phase for _, m in self.labbot(_PHASE, key))

    # ---- the checks ----
    def run(self):
        self.prerequisites()
        if any(c["group"] == "prerequisite" and c["status"] != "pass" for c in self.checks):
            return self.verdict()
        bp = backpack_links(self.snap("a1-start"), self.snap("a1-backpack"))
        self.plan_steps()
        self.negatives()
        c1 = self.capture_of("A1", "s1", "s1-live", bp)
        self.join_of("A2", "j2", c1, "j2-live", "s1-live", bp)
        self.coverage(c1, bp)
        c2 = self.capture_of("A2", "s2", "j2-after-take", bp, removal=c1)
        self.join_of("A3", "j3", c2, "j3-live", "j2-after-take", bp, removal=True)
        return self.verdict()

    def prerequisites(self):
        g = "prerequisite"
        off = [ln for ln in self.lines if "labbot: saved rejoins off (" in ln]
        if off:
            self.missing("pre.saved-rejoins", g, "kiln.labbot resolves saved rejoins", off[0][off[0].find("labbot:"):])
        else:
            self.ok("pre.saved-rejoins", g, True, "no 'labbot: saved rejoins off' line", "none")
        for p in self.plan.get("prereq", []):
            self.missing("pre.lab", g, "the instrumented lab build and the carried-lab-test mod", p)
        mapped = [o for o in self.objs if o and "kind" in o]
        if not mapped:
            self.missing("pre.instrumented", g, "carried-lab map lines from the lab build's Kiln.Saves",
                         "no 'carried-lab: {\"kind\": ...}' line: this lab does not run the instrumented Kiln.Saves")
        elif all(not o.get("ok") and "are off" in (o.get("why") or "") for o in mapped):
            self.missing("pre.instrumented", g, "kiln.items' carried pairs on (items.storage.carried)", mapped[0].get("why"))
        else:
            self.ok("pre.instrumented", g, True, "carried-lab map lines present", f"{len(mapped)} map lines")

    def plan_steps(self):
        steps = self.plan.get("steps", [])
        bad = [s for s in steps if not s.get("ok") and not s.get("optional")]
        skipped = [s for s in steps if not s.get("ok") and s.get("optional")]
        if skipped:
            self.add("run.optional-steps", "scenario", "observed", "(observation) optional steps",
                     "; ".join(f"{s['step']}: {s.get('error', '?')}" for s in skipped))
        if bad:
            self.missing("run.steps", "scenario", "every scenario step completed",
                         "; ".join(f"{s['step']}: {s.get('error', '?')}" for s in bad))
        else:
            self.ok("run.steps", "scenario", True, "every scenario step completed", f"{len(self.plan.get('steps', []))} steps")

    def negatives(self):
        g = "negative"
        for key, kind in (("N1", "missing"), ("B2", "incomplete"), ("A5", "stale")):
            if key not in self.plan["bots"]:
                self.missing(f"neg.{kind}", g, f"a saved join refused ({kind})", "not run")
                continue
            refused = self.labbot(_REFUSED, key, kind)
            in_game = self.reached(key, "InGame")
            self.ok(f"neg.{kind}", g, bool(refused) and not in_game,
                    f"labbot: 'saved character refused ({kind})' for bot {self.plan['bots'][key].get('id')}, never in game",
                    f"refused ({kind}): {'yes' if refused else 'no'}; in game: {'yes' if in_game else 'no'}; reason: "
                    f"{self.plan['bots'][key].get('reason', '?')}")
        if "B1" in self.plan["bots"]:
            no = self.labbot(_KEEPS_NO, "B1", "incomplete")
            self.ok("neg.dropped-keeps-nothing", g, bool(no), "labbot: B1 'keeps no saved character (incomplete)' after its drop",
                    "seen" if no else "not seen")
        for key, label in (("A1", "fresh keeping join"), ("A4", "fresh ordinary join")):
            b = self.plan["bots"].get(key)
            if not b or "entity" not in b:
                self.missing(f"neg.fresh-{key}", g, f"a {label} in game", "not run")
                continue
            ok_maps = self.maps("join", key)
            s, e = self.seg(key)
            whys = sorted({o.get("why") for o in self.objs[s:e] if o and o.get("kind") == "join" and not o.get("ok")})
            prod = [m.group(2) for ln in self.lines[s:e] if (m := _CARRIED.search(ln)) and b["name"] in m.group(1)]
            # a keeping fresh join says it is "a new character"; an ordinary join is one by definition
            new = [m for _, m in self.labbot(_KEEP_JOIN, key) if m.group(3) is None] if b.get("keep") else [True]
            self.ok(f"neg.fresh-{key}", g, not ok_maps and bool(new),
                    f"{label}: a new character, no join map for its player (a fresh login is never a rejoin)",
                    f"join maps of its player: {len(ok_maps)}; refusals seen: {whys or 'none'}; production 'join pairs': "
                    f"{prod or 'no line'}")

    def capture_of(self, key, tag, snap_label, bp, removal=None):
        g = "capture" if removal is None else "removal"
        mark = self.plan["marks"].get(f"{tag}-save")
        after = self.maps("capture", key, lo=mark)
        cap = self.maps("capture", key)
        if not after or not cap:
            self.missing(f"{tag}.capture", g, f"a capture map of {key} after save {tag}", "none in its session")
            return None
        first, last = after[0][1], cap[-1][1]
        snap = self.snap(snap_label)
        self.ok(f"{tag}.complete", g, first.get("complete") and first.get("reason") == 0 and last.get("complete"),
                "capture complete, reason 0 (every record from one observed conversion)",
                f"save {tag}: complete {first.get('complete')} reason {first.get('reason')}; last of the session: complete "
                f"{last.get('complete')} reason {last.get('reason')}")
        self.ok(f"{tag}.same-records", g, first.get("witness") == last.get("witness"),
                "the save's capture and the session's last capture (its logout) have one witness: nothing changed between",
                f"{first.get('witness')} / {last.get('witness')}")
        if snap is None:
            self.missing(f"{tag}.live", g, f"snapshot {snap_label}", "missing")
            return last
        self.match_live(tag, g, first, snap, bp, selections=removal is None)
        if removal is not None:
            removed = (self.plan.get("removed") or {}).get("entity")
            ents = {p["entity"] for p in last["pairs"]}
            self.ok(f"{tag}.removed", g, removed is not None and removed not in ents and len(last["pairs"]) == len(removal["pairs"]) - 1,
                    "the taken twin has no pair any more; one pair fewer than the first capture",
                    f"taken entity {removed}: {'still paired' if removed in ents else 'no pair'}; pairs {len(removal['pairs'])} -> "
                    f"{len(last['pairs'])}")
        return last

    def selected(self):
        """The reference selections the driver made (RangedWeapon, Arrow, ...): session-1 entities and plain contents."""
        ents, plain = set(), set()
        for where, role in (self.plan.get("equipped") or {}).items():
            if where not in REFERENCE_SLOTS:
                continue
            for r in self.plan.get("roles", {}).get(role, []):
                if r.get("entity"):
                    ents.add(r["entity"])
                else:
                    plain.add((r.get("item"), r.get("count")))
        return ents, plain

    def match_live(self, tag, g, cap, snap, bp, selections=True):
        pairs = cap.get("pairs", [])
        by_entity, plain = owned_slots(snap)
        pe = collections.defaultdict(list)
        for p in pairs:
            if p["entity"]:
                pe[p["entity"]].append(p)
        bad, record_slot_equal = [], 0
        for e, s in sorted(by_entity.items()):
            ps = pe.get(e, [])
            if len(ps) != 1:
                bad.append(f"entity {e} ({s.get('name')}): {len(ps)} pairs")
                continue
            p, want = ps[0], place_of(s, bp)
            if p["item"] != s.get("item") or p["count"] != s.get("count"):
                bad.append(f"entity {e}: pair item {p['item']} x{p['count']}, live {s.get('item')} x{s.get('count')}")
            if want is not None and p["place"] != want:
                bad.append(f"entity {e} ({s.get('name')}, {s.get('category')} link {s.get('link')}): pair place {p['place']}, live {want}")
            record_slot_equal += p.get("slot") == s.get("index")
        phantom = [e for e in pe if e not in by_entity]
        if phantom:
            bad.append(f"pairs with entities no live item has: {phantom}")
        self.ok(f"{tag}.entities", g, not bad,
                "each live item entity in exactly one pair: its own entity, item and count, at the place of its live slot "
                "(Equipment/Customization: worn; a backpack link: extra; other Generic: main)",
                "; ".join(bad) or f"{len(by_entity)} entity items, each paired at its place")
        live_plain = collections.Counter((s.get("item"), s.get("count")) for s in plain)
        pair_plain = collections.Counter((p["item"], p["count"]) for p in pairs if not p["entity"])
        self.ok(f"{tag}.plain-stacks", g, live_plain == pair_plain,
                "the stacks without an entity: one pair each (entity 0) with the stack's own item and count",
                f"live {dict(live_plain)}; pairs {dict(pair_plain)}")
        places = [(p["place"], p["index"]) for p in pairs]
        worn = [p for p in pairs if p["place"] == "worn"]
        dup = [k for k, n in collections.Counter(places).items() if n > 1]
        self.ok(f"{tag}.places", g, not dup and all(0 <= p["index"] <= 15 for p in worn) and all(p["place"] in ("worn", "main", "extra") for p in pairs),
                "one pair per place; worn ordinals 0..15", f"{len(pairs)} pairs; duplicate places {dup or 'none'}")
        worn_live = [s for s in by_entity.values() if s.get("category") in WORN_CATEGORIES]
        ref_ents, ref_plain = self.selected() if selections else (set(), set())
        refs = [s for s in by_entity.values() if s.get("entity") in ref_ents]
        refs += [s for s in plain if (s.get("item"), s.get("count")) in ref_plain]
        ref_bad = [f"{s.get('name')} in a {s.get('category')} slot" for s in refs if s.get("category") != "Generic"]
        ref_bad += [f"{s.get('name')} worn-paired" for s in refs
                    if s.get("entity") and any(p["place"] == "worn" and p["entity"] == s["entity"] for p in pairs)]
        self.ok(f"{tag}.references", g, len(worn) == len(worn_live) and not ref_bad,
                "worn pairs only for owned equipment; a reference selection (ranged weapon, arrows) stays a Generic record",
                f"worn pairs {len(worn)}, live owned equipment {len(worn_live)}; selections {len(refs)}"
                + (f": {'; '.join(ref_bad)}" if ref_bad else ", none worn"))
        if selections:
            self.refs_seen = len(refs)
        self.add(f"{tag}.record-slot", g, "observed", "(observation) a pair's record slot byte vs its live slot index",
                 f"{record_slot_equal} of {len(by_entity)} entity pairs equal")

    def join_of(self, key, tag, cap, snap_label, before_label, bp, removal=False):
        g = "join" if not removal else "removal"
        b = self.plan["bots"].get(key) or {}
        if cap is None or "entity" not in b:
            self.missing(f"{tag}.join", g, f"{key} in game with a capture to compare", "not available")
            return None
        joins = self.maps("join", key)
        if not joins:
            s, e = self.seg(key)
            whys = sorted({o.get("why") for o in self.objs[s:e] if o and o.get("kind") == "join" and not o.get("ok")})
            self.ok(f"{tag}.join", g, False, f"a join map for {key}'s player after its saved rejoin", f"none; refusals {whys or 'none'}")
            return None
        _, j = joins[0]
        kept = [int(m.group(3)) for _, m in self.labbot(_KEPT, self.previous(key))]
        rejoin = [m.group(3) for _, m in self.labbot(_KEEP_JOIN, key)]
        self.ok(f"{tag}.saved-login", g, bool(kept) and bool(rejoin) and rejoin[0] is not None and int(rejoin[0]) == kept[-1],
                "the rejoin logged in as the kept character: the save version it uploaded is the one kept at the logout",
                f"kept {kept or 'none'}; uploaded {rejoin or 'none'}")
        self.ok(f"{tag}.complete", g, j.get("complete") and j.get("reason") == 0, "join map complete, reason 0",
                f"complete {j.get('complete')} reason {j.get('reason')}")
        self.ok(f"{tag}.witness", g, j.get("witness") == cap.get("witness") and j.get("character") == cap.get("character"),
                "the join's read witness W_g equals the kept capture's witness W; the same character",
                f"W_g {j.get('witness')} W {cap.get('witness')}; character {j.get('character')} / {cap.get('character')}")
        cp = {(p["place"], p["index"]): p for p in cap.get("pairs", [])}
        jp = {(p["place"], p["index"]): p for p in j.get("pairs", [])}
        diff = [f"{k}: no capture pair" if k not in cp else f"{k}: record {jp[k]['record']} != {cp[k]['record']}"
                for k in jp if k not in cp or cp[k]["record"] != jp[k]["record"]]
        self.ok(f"{tag}.records", g, not diff, "every join pair's record hash equals the capture's at the same place",
                "; ".join(diff) or f"{len(jp)} places equal")
        want = {k for k, p in cp.items() if p["entity"]}
        plain = {k for k, p in cp.items() if not p["entity"]}
        self.ok(f"{tag}.rebuilt-set", g, set(jp) == want,
                "a join pair for each record the capture took from an item entity, and none other",
                f"missing {sorted(want - set(jp)) or 'none'}; unexpected {sorted(set(jp) - want) or 'none'}")
        self.ok(f"{tag}.plain-missing", g, not (plain & set(jp)),
                "a plain stack's record has no join pair: missing, never ambiguous", f"{len(plain)} plain records, "
                f"{len(plain & set(jp))} with a join pair")
        worn_hash = collections.Counter(p["record"] for p in cap.get("pairs", []) if p["place"] == "worn")
        amb_bad, amb_seen = [], 0
        for k, p in jp.items():
            expect = p["place"] == "worn" and worn_hash[p["record"]] >= 2
            amb_seen += bool(p.get("ambiguous"))
            if bool(p.get("ambiguous")) != expect:
                amb_bad.append(f"{k}: ambiguous {p.get('ambiguous')}, expected {expect}")
        self.ok(f"{tag}.ambiguity", g, not amb_bad,
                "a worn pair is ambiguous exactly when its record equals another worn record (twins); list pairs never are",
                "; ".join(amb_bad) or f"{amb_seen} ambiguous pairs, all of equal worn records")
        self.rebuilt(tag, g, j, cap, snap_label, before_label, bp)
        if removal:
            rm = self.plan.get("removed") or {}
            after = self.snap(snap_label)
            pos = rm.get("position")
            here = [s for s in (after or {}).get("slots", []) if [s.get("link"), s.get("index")] == pos]
            self.ok(f"{tag}.removed-empty", g, after is not None and pos is not None and all(s.get("empty") for s in here),
                    "the taken twin's slot is empty after the rejoin", f"slot at link/index {pos}: "
                    f"{'empty' if here and all(s.get('empty') for s in here) else here or 'not found'}")
        s, e = self.seg(key)
        prod = [m.group(2) for ln in self.lines[s:e] if (m := _CARRIED.search(ln)) and b.get("name", "?") in m.group(1)]
        if prod:
            self.ok(f"{tag}.production-line", g, prod[0] == str(len(j.get("pairs", []))),
                    "Kiln.Saves' own 'carried: ... join pairs N' line names the same number of pairs", f"{prod[0]} vs {len(j.get('pairs', []))}")
        else:
            self.add(f"{tag}.production-line", g, "observed", "(observation) Kiln.Saves' own 'carried:' line", "not seen")
        return j

    def rebuilt(self, tag, g, j, cap, snap_label, before_label, bp):
        after, before = self.snap(snap_label), self.snap(before_label)
        if after is None or before is None:
            self.missing(f"{tag}.rebuilt", g, f"snapshots {before_label} and {snap_label}", "missing")
            return
        live = collections.defaultdict(list)
        for s in after.get("slots", []):
            if not s.get("empty") and s.get("entity"):
                live[s["entity"]].append(s)
        was = {}
        for s in before.get("slots", []):
            if not s.get("empty") and s.get("entity"):
                was.setdefault(s["entity"], s)
        cp = {(p["place"], p["index"]): p for p in cap.get("pairs", [])}
        bad, same_entity, amb = [], 0, 0
        for p in j.get("pairs", []):
            k = (p["place"], p["index"])
            slots = live.get(p["entity"], [])
            if not slots:
                bad.append(f"{k}: built entity {p['entity']} is in no slot")
                continue
            s = next((x for x in slots if x.get("category") == "Generic"), slots[0])  # a reference view counts at its Generic slot
            if s.get("item") != p["item"] or s.get("count") != p["count"]:
                bad.append(f"{k}: slot holds {s.get('item')} x{s.get('count')}, pair {p['item']} x{p['count']}")
            want = place_of(s, bp)
            if want is not None and want != p["place"]:
                bad.append(f"{k}: built item in a {want} slot")
            c = cp.get(k)
            same_entity += bool(c and c["entity"] == p["entity"])
            if p.get("ambiguous"):
                amb += 1
                continue  # which worn record it came from is not known: never placed by it
            src = was.get(c["entity"]) if c else None
            if src is None or [src.get("link"), src.get("index")] != [s.get("link"), s.get("index")]:
                bad.append(f"{k}: rebuilt at link/index {[s.get('link'), s.get('index')]}, captured from "
                           f"{[src.get('link'), src.get('index')] if src else 'no live slot'}")
        self.ok(f"{tag}.rebuilt", g, not bad,
                "each built entity is a live item with the record's item and count, in a slot of the pair's place, at the slot "
                "the captured item had (ambiguous pairs: not placed)",
                "; ".join(bad) or f"{len(j.get('pairs', []))} built items, {amb} ambiguous left unplaced")
        self.add(f"{tag}.entity-ids", g, "observed", "(observation) entity ids are not assumed to persist",
                 f"{same_entity} of {len(j.get('pairs', []))} built entities have the captured item's id")

    def previous(self, key):
        return {"A2": "A1", "A3": "A2"}.get(key, key)

    def coverage(self, cap, bp):
        if cap is None:
            return
        pairs = cap.get("pairs", [])
        have = {p["place"] for p in pairs}
        worn_twins = any(n >= 2 for n in collections.Counter(p["record"] for p in pairs if p["place"] == "worn").values())
        list_twins = any(n >= 2 for n in collections.Counter((p["item"], p["place"]) for p in pairs if p["place"] != "worn" and p["entity"]).values())
        plain = any(not p["entity"] for p in pairs)
        gaps = [w for w, ok in (("worn", "worn" in have), ("main", "main" in have), ("extra (backpack)", "extra" in have and bp),
                                ("worn twins with equal records", worn_twins), ("list twins", list_twins), ("a plain stack", plain),
                                ("a reference selection", getattr(self, "refs_seen", 0) > 0)) if not ok]
        if gaps:
            self.missing("coverage", "capture", "worn, main and backpack places, worn and list twins, a plain stack and a reference",
                         "missing: " + ", ".join(gaps))
        else:
            self.ok("coverage", "capture", True, "worn, main and backpack places, worn and list twins, a plain stack and a reference",
                    "all present")

    def verdict(self):
        st = [c["status"] for c in self.checks]
        code = EXIT_FAIL if "fail" in st else EXIT_INCONCLUSIVE if "inconclusive" in st else EXIT_PASS
        return code, self.checks


def judge(lines, plan):
    return Judge(lines, plan).run()


# ---------------------------------------------------------------------------------------------- output ------------
def write(out, lines, plan, code, checks):
    os.makedirs(out, exist_ok=True)
    with open(os.path.join(out, "lines.log"), "w", encoding="utf-8") as f:
        f.writelines(ln + "\n" for ln in lines)
    with open(os.path.join(out, "plan.json"), "w", encoding="utf-8") as f:
        json.dump(plan, f, indent=1)
    verdict = {"verdict": {EXIT_PASS: "pass", EXIT_FAIL: "fail", EXIT_INCONCLUSIVE: "inconclusive"}[code], "exit": code, "checks": checks}
    with open(os.path.join(out, "verdict.json"), "w", encoding="utf-8") as f:
        json.dump(verdict, f, indent=1)
    md = [f"# carried pairs over a saved rejoin: {verdict['verdict']}", "",
          "Lab evidence from this run's kiln.log (lines.log); observations are reported, not judged.", "",
          "| group | check | status | expected | observed |", "|---|---|---|---|---|"]
    md += [f"| {c['group']} | {c['id']} | {c['status']} | {c['expected']} | {str(c['observed']).replace('|', '/')} |" for c in checks]
    with open(os.path.join(out, "VERDICT.md"), "w", encoding="utf-8") as f:
        f.write("\n".join(md) + "\n")
    return verdict


def instrumented(lab_dir):
    """Whether the lab runs the instrumented Kiln.Saves its stamp names (None) or why not."""
    stamp = os.path.join(lab_dir, STAMP)
    dll = os.path.join(lab_dir, "kiln/host/Kiln.Saves.dll")
    try:
        text = open(stamp, encoding="utf-8").read()
    except OSError:
        return f"no {STAMP}: this lab was not deployed from the instrumented lab build"
    m = re.search(r"^Kiln\.Saves\.dll sha256 ([0-9a-f]{64})$", text, re.M)
    try:
        have = hashlib.sha256(open(dll, "rb").read()).hexdigest()
    except OSError:
        return "no kiln/host/Kiln.Saves.dll in the lab"
    if not m or m.group(1) != have:
        return "kiln/host/Kiln.Saves.dll is not the one the lab build's stamp names"
    return None


def live(args):
    sys.path.insert(0, HERE)
    import labbot  # noqa: E402  (tools/labbot/labbot.py)
    lab_dir = args.lab_dir or os.environ.get("KILN_LAB_DIR", "")
    out = args.out or os.environ.get("KILN_LAB_OUT", "") or "."
    port = args.port or int(os.environ.get("KILN_LAB_PORT", "0") or 0)
    if not lab_dir or not port:
        print("verify_carried_rejoin: run me as a lab driver (KILN_LAB_DIR, KILN_LAB_PORT) or give --lab-dir and --port", file=sys.stderr)
        return EXIT_INCONCLUSIVE
    log = KilnLog(os.path.join(lab_dir, "kiln/logs/kiln.log"))
    plan = {"version": 1, "items": ITEMS, "bots": {}, "snaps": {}, "marks": {}, "roles": {}, "actions": [], "steps": [], "prereq": []}
    why = instrumented(lab_dir)
    if why:
        plan["prereq"].append(why)
    else:
        plan["build"] = open(os.path.join(lab_dir, STAMP), encoding="utf-8").read().strip().splitlines()
        try:
            log.wait(lambda ln: "carried-lab-test: /cl ready" in ln, 0, 60, "carried-lab-test")
        except StepError as e:
            plan["prereq"].append(f"{e} (is mods/tests/carried-lab-test installed?)")
    log.poll()
    if not plan["prereq"] and not any("labbot: saved rejoins off (" in ln for ln in log.lines):
        lab = labbot.Lab(port, name="carried-lab")
        sc = Scenario(lab, log, plan, labbot)
        try:
            sc.run()
        finally:
            sc.cleanup()
            plan["marks"]["end"] = log.mark()
            lab.close()
    time.sleep(1)
    log.poll()
    code, checks = judge(log.lines, plan)
    v = write(out, log.lines, plan, code, checks)
    print(f"carried pairs over a saved rejoin: {v['verdict']} ({sum(c['status'] == 'pass' for c in checks)} passed, "
          f"{sum(c['status'] == 'fail' for c in checks)} failed, {sum(c['status'] == 'inconclusive' for c in checks)} inconclusive); "
          f"{os.path.join(out, 'VERDICT.md')}")
    for c in checks:
        if c["status"] in ("fail", "inconclusive"):
            print(f"  {c['status']}: {c['id']}: {c['observed']}")
    return code


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--judge", metavar="DIR", help="judge DIR/lines.log and DIR/plan.json again (offline)")
    ap.add_argument("--port", type=int, default=0)
    ap.add_argument("--lab-dir", default="")
    ap.add_argument("--out", default="")
    args = ap.parse_args(argv)
    if args.judge:
        with open(os.path.join(args.judge, "lines.log"), encoding="utf-8") as f:
            lines = f.read().splitlines()
        with open(os.path.join(args.judge, "plan.json"), encoding="utf-8") as f:
            plan = json.load(f)
        code, checks = judge(lines, plan)
        v = write(args.out or args.judge, lines, plan, code, checks)
        print(f"carried pairs over a saved rejoin: {v['verdict']}")
        return code
    return live(args)


if __name__ == "__main__":
    sys.exit(main())
