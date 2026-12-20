#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline only. Exercise the real scenario, log reader and judge over a scripted control peer."""
import copy
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
import verify_carried_rejoin as v

BUILD = dict(commit="a" * 40, stamp="b" * 64, patch="c" * 64, archive="d" * 64, pair="e" * 40, pair_archive="f" * 64)
# Test fixture positions (logical pages of 8): two generic pages, one equipment page, then the worn backpack's two pages
# at one virtual link, the first its own inventory. Relayout includes currency and a second equipment page throughout.
SLOTS = {"backpack": 16, "helmet": 17, "Ring0": 18, "Ring1": 19, "bow": 0,
         "sword1": 3, "sword2": 11, "craft": 24, "logs": 1, "arrows": 12}
TYPES = dict(backpack=60, helmet=50, ring=40, bow=30, sword=20, craft=10, logs=99, arrows=98)
WORLD = "0123456789abcdef"  # the private observer's digest of the lab world's GUID
# Scripted departures from a single-flight logout save (FakeLab.logout), each of which bind() must leave inconclusive.
FAULTS = ("refused", "coalesced", "early", "retry", "competing", "failed")


class PeerError(Exception):
    pass


class FakeLab:
    LabBotError = PeerError

    def __init__(self, path, swap=False, auto=False, in_bag=False, periodic=False, relayout=False, permute=False,
                 own_page=True, fault=None, at=4, retire=True):
        self.path, self.swap = path, swap
        self.auto, self.in_bag = auto, in_bag
        self.periodic = periodic
        # relayout: every saved rejoin after A1 reads as trial 1's A2 did (other links, Equipment and Currency moved
        # relative to Generic, helmet and backpack in each other's Equipment cell, the same named selections).
        # permute: those rejoins also rebuild the two main pages in each other's place. own_page: False makes the
        # backpack's pages other entities than the backpack item, so no page names the worn backpack.
        self.relayout, self.permute, self.own_page = relayout, permute, own_page
        # fault: one of FAULTS at the logout of bot `at`. retire: kiln.items posts the saved joins' LEFT.
        self.fault, self.at, self.retire = fault, at, retire
        self.id = self.revision = self.ordinal = 0
        self.active = False
        self.taken = None
        # kiln.saves as labbot's private observer reads it: queued events, its cursor, the newest SAVING it saw.
        self.events, self.last, self.cursor, self.saving, self.boundaries, self.left = [], 0, 0, (0, 0), 0, 0
        self.world = self.gen = self.version = 0  # world revision; the bot's Save2 generation and version
        self.kept = None
        self.push("loaded")
        self.log("labbot: on (lab port 321, policy any; bot players for tests only, never on a public server)")
        self.log("carried-lab-test: /cl ready (lab bots only)")

    def log(self, text):
        with self.path.open("a") as f:
            print("[I 05:06:07.890] [lab] " + text, file=f)

    def native(self, s):
        self.log("labbot: bot %d 'CL Alder'" % self.id + s)

    def emit(self, row):
        if "kind" in row:
            self.ordinal += 1
            row.update(ordinal=self.ordinal, refused=False)
        self.log("carried-lab: " + json.dumps(row))

    def lab(self, row):
        self.log("labbot-lab: " + json.dumps(row))

    def push(self, kind, **fields):
        self.last += 1
        row = dict(lab="saves", type=kind, seq=self.last, save=0, revision=0, result=0, reason=0, flags=2, world=WORLD)
        row.update(fields)
        self.events.append(row)
        return row

    def drain(self):
        for row in self.events:
            self.lab(dict(row, after=self.cursor))
            self.cursor = row["seq"]
            if row["type"] == "saving":
                self.saving = row["seq"], row["revision"]
        self.events = []

    def accept(self, reason):
        """The game accepts a world save while none runs: SAVING, delivered inside the request, its next revision."""
        return self.push("saving", revision=self.world + 1, reason=reason, flags=3)

    def write(self, save, result=0):
        self.world = save["revision"] if result == 0 else self.world
        self.push("written" if result == 0 else "failed", save=save["seq"], revision=save["revision"], result=result)

    def digest(self):
        return format(1 << 60 | self.id << 32 | self.version, "016x")

    def publish(self, version, final, copy=True):
        """The save reaches the bot's Save2 slot one generation on. A keeping bot copies it before acknowledging."""
        self.gen += 1
        self.version = version
        if copy:
            self.drain()
            self.lab(dict(lab="copy", bot=self.id, slot=15, ok=True, final=final, version=version, generation=self.gen,
                          digest=self.digest(), bytes=1024))

    def boundary(self):
        self.drain()
        self.boundaries += 1
        self.lab(dict(lab="boundary", n=self.boundaries, saving=self.saving[0], revision=self.saving[1], cursor=self.cursor,
                      cancelled=False, unwinding=False, bots=[dict(bot=self.id, slot=15, read=True, handle_ok=True, state=2,
                                                                     version=self.version, generation=self.gen)]))

    def autosave(self):
        s = self.accept(1)
        self.carried("capture", save=s)
        self.write(s)
        self.publish(200 + self.revision, final=False)

    def players(self):
        return [16] if self.active else []

    def status(self):
        return dict(available=True, bots=int(self.active))

    def bots(self):
        return []

    def join(self, name, keep, saved):
        self.id += 1
        assert name == "CL Alder" and keep == (self.id != 6) and saved == (self.id in (1, 3, 4, 5, 7, 9))
        self.refusal = {1: "missing", 7: "stale", 9: "incomplete"}.get(self.id)
        if self.refusal:
            self.native(": saved character refused (%s): private detail" % self.refusal)
            return self
        self.active = True
        self.gen = self.version = 0  # a new Save2 slot
        self.slots, self.selected = {}, {}
        if self.id in (4, 5):
            for idx, (role, pos) in enumerate(SLOTS.items()):
                if role == "sword1" and self.id == 5:
                    continue
                item = TYPES[{"Ring0": "ring", "Ring1": "ring", "sword1": "sword", "sword2": "sword"}.get(role, role)]
                self.fill(pos, item, idx + 1)
            self.selected = dict(Backpack=16, ArmourHead=17, Ring0=18, Ring1=19, RangedWeapon=0, Arrow=12)
        if saved:
            self.native(" is its kept character (save version %d, 1024 upload bytes) and keeps its character saves" % (self.id - 1))
        elif keep:
            self.native(" is a new character and keeps its character saves")
        if keep:
            self.native(" Save2 accepted " + ("saved entity" if saved else "creator"))
            if saved:
                self.lab(dict(lab="sent", bot=self.id, slot=15, sent=True, **self.kept))
        self.native(" spawning -> in game: in game (slot 15, machine 0x1, player 0x2, entity 16, record state 3)")
        if saved:
            self.carried("join")
        else:
            self.emit(dict(kind="join", ok=False, id=0, player=16))
        return self

    def wait_ready(self, timeout):
        if self.refusal:
            raise PeerError("arbitrary peer reply")
        return dict(id=self.id, name="CL Alder", entity=16, slot=15, phase="InGame", character=str(uuid.UUID(int=1)))

    def info(self):
        return dict(phase="Failed")

    def stay(self, seconds):
        pass

    def logout(self, keep):
        """labbot end_game's bracketed request, then the game's single-flight save: CapturesDone, the worker's write, one
        publication to the bot's slot. A fault scripts one departure from that order at bot `at`."""
        fault = self.fault if self.id == self.at else None
        gen0, ver0 = self.gen, self.version
        self.drain()
        start = self.cursor
        s = None if fault == "refused" else self.accept(3)
        if fault == "coalesced":
            self.accept(3)
        self.drain()
        self.lab({"lab": "final", "bot": self.id, "slot": 15, "keep": keep, "fin": True, "call": True, "ok": True,
                  "status": True, "from": start, "to": self.cursor, "accepted": 0 if s is None else 1 + (fault == "coalesced"),
                  "refused": int(s is None), "gen_ok": keep, "gen0": gen0 if keep else 0, "ver0": ver0 if keep else 0,
                  "handle_ok": keep})
        if s is None:
            s = self.accept(1)  # a later autosave publishes the final request
        if fault == "early":  # an earlier publication consumed the final request before this save's capture
            self.publish(self.id, final=True)
        if self.id in (3, 4, 5):
            self.carried("capture", True, save=s)
        if keep:
            self.boundary()
            if fault == "retry":
                self.boundary()
        if fault == "competing":
            self.accept(1)
        self.write(s, result=1 if fault == "failed" else 0)
        if fault != "early":
            self.publish(self.id, final=True, copy=keep)

    def leave(self, drop=False, timeout=90):
        self.native(" leaves (drop)" if drop else " leaves (logout)")
        keep = self.id != 6
        if not drop:
            self.logout(keep)
        if drop:
            self.native(" keeps no saved character (incomplete): dropped")
        elif keep:
            self.native(" kept its final save for a saved rejoin: version %d, generation %d, 100 entity bytes" %
                        (self.version, self.gen))
            self.kept = dict(version=self.version, digest=self.digest(), bytes=1024)
            self.lab(dict(lab="kept", bot=self.id, slot=15, generation=self.gen, final=True, acked=True, confirmed=True,
                          logged_out=True, **self.kept))
        self.native(" leaving -> left: logged out (slot 15, machine 0x1, player 0x2, entity 16, record state 0)")
        if self.id in (3, 4, 5) and self.retire:
            self.left += 1
            self.lab(dict(lab="storage", type="left", seq=self.left, slot=15, join=self.id, player=16))
        self.active = False
        return dict(phase="Left")

    def fill(self, pos, item, serial):
        entity = 0 if item in (98, 99) else self.id * 100 + serial
        ref = dict(entity=entity, serial=serial) if entity else None
        self.slots[pos] = dict(item=item, entity=entity, count={98: 20, 99: 37}.get(item, 1),
                               ref=ref, gear=bool(entity), equipped=pos >= 16 and pos < 24)

    def give(self, item, count):
        role = next(r for r, name in v.ITEMS.items() if name == item)
        pos = {"logs": 1, "arrows": 12, "bow": 0, "craft": 7, "sword": 11 if 3 in self.slots else 3}.get(role, 2)
        if role == "craft" and self.in_bag:
            pos = 24
        if self.auto and role in ("backpack", "ring", "bow", "arrows"):
            where = {"backpack": "Backpack", "ring": "Ring1" if 18 in self.slots else "Ring0",
                     "bow": "RangedWeapon", "arrows": "Arrow"}[role]
            self.selected[where] = pos = dict(Backpack=16, Ring0=18, Ring1=19, RangedWeapon=0, Arrow=12)[where]
        assert pos not in self.slots
        self.fill(pos, TYPES[role], len(self.slots) + 1)
        return dict(done=count)

    def relaid(self):
        return self.relayout and self.id >= 4

    def pages(self):
        """Read (link) order: (logical page, category, InventorySetup link; a Virtual link's pages share its index)."""
        worn = "Backpack" in self.selected
        if self.relaid():
            main = [(1, "Generic", 2), (0, "Generic", 3)] if self.permute else [(0, "Generic", 2), (1, "Generic", 3)]
            return ([(2, "Equipment", 0), (6, "Equipment", 1)] + main +
                    [(p, "Generic", 4) for p in (3, 4) if worn] + [(5, "Currency", 5)])
        base = [(0, "Generic", 0), (1, "Generic", 1), (2, "Equipment", 2)]
        if self.relayout:
            base.extend([(5, "Currency", 3), (6, "Equipment", 4)])
        return base + [(p, "Generic", len(base)) for p in (3, 4) if worn]

    def page_inv(self, page):
        if page == 3 and self.own_page and "Backpack" in self.selected:
            return self.slots[self.selected["Backpack"]]["entity"]  # the worn backpack's own inventory, as in the game
        return self.id * 10 + page

    def index(self, page, j):
        """The logical cell of physical cell j (an involution): a relaid Equipment page swaps backpack and helmet."""
        return {0: 1, 1: 0}.get(j, j) if page == 2 and self.relaid() else j

    def cell(self, pos):
        return format(self.page_inv(pos // 8) | (self.index(pos // 8, pos % 8) << 32), "x")

    def inventory(self):
        return [dict(slot=self.cell(i), **s) for i, s in self.slots.items()]

    def command(self, line):
        _, op, *args, token = line.split()
        o = dict(event=op, bot=self.id)
        if op == "snap":
            read = self.pages()
            pages = [dict(inv=self.page_inv(p), category=c) for p, c, _ in read]
            cells = [dict(slot=format(page["inv"] | j << 32, "x"), index=j, link=link, empty=pos not in self.slots,
                          **page, **self.slots.get(pos, {}))
                     for page, (p, _, link) in zip(pages, read) for j in range(8) for pos in [8 * p + self.index(p, j)]]
            self.emit(dict(**o, slots=cells, inventories=pages, label=token, entity=16,
                           selected={k: self.cell(pos) for k, pos in self.selected.items()}))
            if self.periodic and token in ("s1-live", "j2-live"):
                self.autosave()
            return dict(found=True, done=True, output=[f"cl snap {token}: {len(cells)} slots logged"])
        o.update(token=token, ok=True)
        if op == "save":
            s = self.accept(4)
            self.carried("capture", save=s)
            self.write(s)
            o["revision"] = s["revision"]
        else:
            pos = next(i for i in self.slots if self.cell(i) == args[0])
            s = self.slots.pop(pos)
            o.update(done=1, item=s["item"])
            if op == "equip":
                where = args[1]
                assert self.selected.get(where) != pos
                dest = dict(Backpack=16, ArmourHead=17, Ring0=18, Ring1=19, RangedWeapon=0, Arrow=12)[where]
                self.selected[where] = dest
                self.slots[dest] = s
            elif op == "move":
                assert args[1] == self.cell(24)
                o.update(slot=args[0], to=args[1], entity=s["entity"], serial=s["ref"]["serial"])
                self.slots[24] = s
            else:
                assert op == "take"
                self.taken = pos
                o.update(slot=self.cell(pos), entity=s["entity"], serial=s["ref"]["serial"])
        self.emit(o)
        if op == "save":
            self.publish(100 + self.revision, final=False)
        return dict(found=True, done=True, output=[f"cl {op} {token} started"])

    def carried(self, kind, left=False, save=None):
        # Fixture records from the independent known layout. The plain log stack occupies main record 1. A capture's
        # revision and saves are its batch's: the world revision and kiln.saves SAVING of the save that froze it.
        join = kind == "join"
        if not join:
            self.revision += 1
        pairs = []
        entries = [("worn", 5, 0, 17), ("worn", 10, 1, 18), ("worn", 11, 2, 19), ("worn", 15, 3, 16),
                   ("main", 0, 0, 0), ("main", 1, 1, 1), ("main", 2, 3, 3),
                   ("main", 3 if 3 in self.slots else 2, 11, 11), ("main", 4 if 3 in self.slots else 3, 12, 12), ("extra", 0, 0, 24)]
        for place, index, slot, pos in entries:
            if pos not in self.slots or (join and pos in (1, 12)):
                continue
            s = self.slots[pos]
            source = 14 - pos if self.swap and pos in (3, 11) and 3 in self.slots else pos
            pairs.append(dict(place=place, index=index, slot=slot, entity=self.slots[source]["entity"],
                              item=s["item"], count=s["count"], ambiguous=False, record=format(123 + pos, "016x")))
        seq = 0 if join else self.revision
        self.emit(dict(kind=kind, id=self.id if join else seq, player=16, slot=15, revision=0 if join else save["revision"],
                       saves=0 if join else save["seq"], seq=seq, tag=seq, left=left, ok=True, complete=True, reason=0,
                       join=self.id, witness=format(len(self.slots) + 1, "016x"), character=v.CHARACTER, pairs=pairs))


def fixture(path, swap=False, **options):
    lab = FakeLab(path, swap, **options)
    log, plan = v.KilnLog(path), v.prepare(321, BUILD)
    with patch.object(v, "digest", return_value=v.CHARACTER), patch.object(v.time, "sleep"), \
            patch.object(v.time, "monotonic", side_effect=range(0, 100000, 10)):
        scenario = v.Scenario(lab, log, plan, lab)
        try:  # the driver's own outcomes as live() records them; anything else is a fixture error
            scenario.run()
        except v.Mismatch:
            plan["failure"] = "mismatch"
        except v.Missing:
            plan["failure"] = "Missing"
        finally:
            scenario.cleanup()
    return lab, log.rows, plan


def generic_links(snap):
    return [s["link"] for s in snap["slots"][::8] if s["category"] == "Generic"]


def exchange(snap, a, b):
    """Two cells of a read swap what they hold. Each keeps its slot, page and link; each selection follows its item."""
    keys = ("empty", "item", "count", "entity", "equipped", "gear", "ref")
    ca, cb = snap["slots"][a], snap["slots"][b]
    held = {k: ca.pop(k) for k in keys if k in ca}, {k: cb.pop(k) for k in keys if k in cb}
    ca.update(held[1])
    cb.update(held[0])
    for where, cell in snap["selected"].items():
        if cell in (ca["slot"], cb["slot"]):
            snap["selected"][where] = cb["slot"] if cell == ca["slot"] else ca["slot"]


class JudgeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        with tempfile.TemporaryDirectory() as d:
            _, cls.rows, cls.plan = fixture(Path(d) / "kiln.log")

    def setUp(self):
        self.r, self.p = copy.deepcopy((self.rows, self.plan))

    def get(self, **attrs):
        return next(row for row in self.r if all(row.get(k) == v for k, v in attrs.items()))

    def code(self, expected):
        status, checks = v.judge(self.r, self.p)
        self.assertEqual(status, expected, checks)

    def test_complete_scenario_and_offline_judge(self):
        self.code(0)
        with tempfile.TemporaryDirectory() as d:
            out = Path(d)
            (out / "plan.json").write_text(json.dumps(self.p))
            (out / "lines.log").write_text("\n".join(map(json.dumps, self.r)))
            self.assertEqual(v.main(["--judge", d]), 0)
            self.assertEqual(json.loads((out / "verdict.json").read_text())["verdict"], "pass")
            (out / "lines.log").write_text("{")
            self.assertEqual(v.main(["--judge", d]), 2)
            self.assertEqual(json.loads((out / "verdict.json").read_text())["verdict"], "inconclusive")

    def test_auto_equipped_gives_and_direct_backpack_placement(self):
        with tempfile.TemporaryDirectory() as d:
            _, self.r, self.p = fixture(Path(d) / "kiln.log", auto=True, in_bag=True)
        self.code(0)
        self.assertEqual([a["command"].split()[0] for a in self.p["actions"]], ["equip", "save", "take", "save"])
        del self.get(label="given-ring-0")["selected"]["Ring0"]
        self.assertNotEqual(v.judge(self.r, self.p)[0], 0)

    def test_backpack_move_needs_the_actual_read_and_stamped_result(self):
        for key in ("serial", "slot", "to", "entity", "item", "source", "destination", "incomplete", "give"):
            with self.subTest(key=key):
                self.setUp()
                before = self.get(label="before-move")["slots"]
                if key == "source":
                    before[7]["ref"]["serial"] += 1
                elif key == "destination":
                    before[24].update(empty=False, item=76, count=1, entity=0, ref=None)
                elif key == "incomplete":
                    before.pop()
                elif key == "give":
                    self.get(label="given-sword-1")["slots"].pop()
                else:
                    self.get(event="move")[key] = 999
                self.assertNotEqual(v.judge(self.r, self.p)[0], 0)

    def test_repeated_captures_include_plain_record_hashes(self):
        self.get(kind="capture", seq=5)["pairs"][5]["record"] = "f" * 16
        self.code(1)

    def test_periodic_capture_after_snapshot_and_before_take(self):
        with tempfile.TemporaryDirectory() as d:
            _, self.r, self.p = fixture(Path(d) / "kiln.log", periodic=True)
        self.code(0)
        for seq in (1, 4):
            pair = self.get(kind="capture", seq=seq)["pairs"][5]
            original = pair["record"]
            pair["record"] = "f" * 16
            self.code(1)
            pair["record"] = original

    def test_circular_twin_swap_does_not_steer_the_driver(self):
        with tempfile.TemporaryDirectory() as d:
            lab, self.r, self.p = fixture(Path(d) / "kiln.log", swap=True)
            self.assertEqual(lab.taken, 3)
            self.code(1)

    def test_map_scope_and_copy_out(self):
        for key, bad in dict(witness="f" * 16, player=2, slot=1, character="b" * 64, reason=7,
                             tag=1, complete=False, ok=False, join=3, id=3, seq=1).items():
            with self.subTest(key=key):
                self.setUp()
                self.get(kind="join", join=4)[key] = bad
                self.code(1)

    def test_rebuilt_pair_fields(self):
        for key, bad in dict(index=55, slot=3, entity=12345, item=45, count=9, place="main",
                             record="e" * 16, ambiguous=True).items():
            with self.subTest(key=key):
                self.setUp()
                self.get(kind="join", join=4)["pairs"][1][key] = bad
                self.code(1)

    def test_ambiguous_twins_never_collapsed_or_assigned(self):
        p = self.get(kind="join", join=4)["pairs"]
        for row in p[1:3]:
            row.update(index=10, ambiguous=True, record="1" * 16)
        status, checks = v.judge(self.r, self.p)
        self.assertEqual(status, 1)
        self.assertIn("ambiguous", checks[-1]["check"])

    def test_missing_duplicate_and_plain_join(self):
        for change in ("missing", "duplicate", "plain"):
            with self.subTest(change=change):
                self.setUp()
                pairs = self.get(kind="join", join=4)["pairs"]
                if change == "missing":
                    pairs.pop()
                else:
                    pairs.append(self.get(kind="capture", seq=1)["pairs"][5] if change == "plain" else pairs[0])
                self.code(1)

    def test_capture_and_logout_independently_required(self):
        for seq in (1, 2, 3, 4):
            with self.subTest(seq=seq):
                self.setUp()
                self.get(kind="capture", seq=seq)["pairs"][0]["entity"] += 1
                self.code(1)

    def test_no_reuse_of_stale_save(self):
        for key, bad in dict(tag=1, revision=1, seq=1, witness="d" * 16).items():
            with self.subTest(key=key):
                self.setUp()
                self.get(kind="capture", seq=2)[key] = bad
                self.code(1)

    def test_leave_bit_is_evidence_only(self):
        # Trial 1's row 53: a clear bit on the final capture. With the final save bound it passes, the bit reported.
        for seq in (2, 4, 5):
            self.get(kind="capture", seq=seq)["left"] = False
        status, checks = v.judge(self.r, self.p)
        self.assertEqual(status, 0, checks)
        self.assertEqual([c["check"] for c in checks if c["status"] == "observed"],
                         ["A%d final capture leave bit clear" % n for n in (1, 2, 3)])
        # Neither bit value binds a capture to the final save: proximity between leave and kept proves no logout.
        for left in (False, True):
            for seq in (2, 4, 5):
                with self.subTest(left=left, seq=seq):
                    self.setUp()
                    row = self.get(kind="capture", seq=seq)
                    row.update(left=left, saves=row["saves"] + 1000)
                    self.code(2)

    def test_no_unchecked_seed_or_terminal_maps(self):
        for case in ("seed", "terminal", "partial", "layout", "early-fresh", "late-join"):
            with self.subTest(case=case):
                self.setUp()
                if case == "seed":
                    self.get(kind="join", join=3)["pairs"] = self.get(kind="join", join=4)["pairs"]
                elif case == "terminal":
                    self.get(kind="capture", seq=5)["pairs"][0]["entity"] += 1
                elif case == "partial":
                    self.get(kind="capture", seq=1)["refused"] = True
                elif case == "layout":
                    self.get(label="a1-backpack")["slots"].pop()
                elif case == "early-fresh":
                    i = self.r.index(self.get(kind="join", id=0))
                    self.r[i-1], self.r[i] = self.r[i], self.r[i-1]
                else:
                    i = self.r.index(self.get(kind="join", join=5))
                    j = self.r.index(self.get(native="leave", bot=5))
                    self.r[i], self.r[j] = self.r[j], self.r[i]
                self.assertNotEqual(v.judge(self.r, self.p)[0], 0)

    def test_discontinuous_observation_stream(self):
        for row in self.r:
            if row.get("kind") in ("join", "capture"):
                row["ordinal"] = 7
        self.assertNotEqual(v.judge(self.r, self.p)[0], 0)

    def test_missing_live_cell(self):
        self.get(label="j3-live")["slots"].pop(3)
        self.code(2)

    def test_a1_proves_the_backpack_page_rule(self):
        # The rule's pages must be the pages equipping the backpack added: a second page off the backpack's link is not.
        for cell in self.get(label="a1-backpack")["slots"][32:40]:
            cell["link"] = 5
        self.code(1)
        # No page that is the worn backpack's own inventory: A1 cannot classify, so the run stops there inconclusive.
        with tempfile.TemporaryDirectory() as d:
            _, self.r, self.p = fixture(Path(d) / "kiln.log", own_page=False)
        self.assertEqual((self.p["failure"], list(self.p["visits"])), ("Missing", ["N1", "A0", "A1"]))
        self.code(2)

    def test_pages_relinked_within_a_visit(self):
        # Only a rejoin may relink. A visit keeps each page at its link, even when every read still classifies.
        for cell in self.get(label="before-move")["slots"]:
            cell["link"] += 1
        self.code(1)

    def test_slot_ref_and_selection(self):
        for mutation in ("serial", "entity", "slot", "link", "selected", "duplicate", "ring", "equip", "take"):
            with self.subTest(mutation=mutation):
                self.setUp()
                snap = self.get(label="j2-live")
                cells = snap["slots"]
                if mutation == "serial":
                    cells[11]["ref"]["serial"] += 1
                elif mutation == "entity":
                    cells[3]["ref"]["entity"] += 1
                elif mutation == "slot":
                    cells[3]["slot"] = "bad"
                elif mutation == "link":
                    cells[24]["link"] = 1
                elif mutation == "selected":
                    snap["selected"]["RangedWeapon"] = cells[18]["slot"]
                elif mutation == "duplicate":
                    cells[11].update(entity=cells[3]["entity"], ref=cells[3]["ref"])
                elif mutation == "ring":
                    snap["selected"].update(Ring0=cells[19]["slot"], Ring1=cells[18]["slot"])
                elif mutation == "equip":
                    self.get(event="equip")["ok"] = False
                else:
                    self.get(event="take")["item"] = 1
                self.code(1)

    def test_fresh_login_or_refusal_cannot_pass(self):
        for mutation in ("fresh", "accepted", "intent", "refused", "drop", "stale", "owner"):
            with self.subTest(mutation=mutation):
                self.setUp()
                if mutation == "fresh":
                    self.get(kind="join", id=0).update(self.get(kind="join", join=3))
                elif mutation == "accepted":
                    self.get(native="accepted", bot=4)["value"] = "creator"
                elif mutation == "intent":
                    self.get(native="intent", bot=4)["value"] = "999"
                elif mutation == "refused":
                    self.get(native="refused")["native"] = "in game"
                elif mutation == "drop":
                    self.get(native="lost")["native"] = "kept"
                elif mutation == "stale":
                    self.get(native="refused", bot=7)["value"] = "missing"
                else:
                    self.get(label="j2-live")["bot"] = 3
                self.code(1)

    def test_optional_arrow_needs_its_own_readback(self):
        self.get(event="equip", token="t6")["ok"] = False
        for label in ("s1-live", "j2-live", "j2-after-take", "j3-live"):
            del self.get(label=label)["selected"]["Arrow"]
        self.code(0)
        self.assertIn("observed", [r["status"] for r in v.judge(self.r, self.p)[1]])
        self.get(event="equip", token="t6")["ok"] = True
        self.code(2)

    def test_foreign_or_delayed_events_and_error_cleanup(self):
        class Stalled(FakeLab):
            def wait_ready(self, timeout):
                raise PeerError("do not write the peer's reply")

        with tempfile.TemporaryDirectory() as d:
            log = v.KilnLog(Path(d) / "log")
            lab = Stalled(log.path)
            plan = v.prepare(321, BUILD)
            scenario = v.Scenario(lab, log, plan, lab)
            lab.id = 1
            with self.assertRaises(PeerError):
                scenario.join("A0")
            scenario.cleanup()
            self.assertFalse(lab.active)
            self.assertNotIn("reply", json.dumps(plan))
        self.get(native="accepted", bot=4)["bot"] = 3
        self.code(1)
        self.setUp()
        self.p["visits"]["A2"]["start"] -= 1
        self.code(1)
        self.setUp()
        self.p["marks"]["s2"] = self.p["marks"]["s1"]
        self.code(1)

    def test_wrong_live_items_and_missing_stamps(self):
        self.get(event="take")["serial"] += 1
        self.code(1)
        self.setUp()
        self.get(label="j3-live")["slots"][1]["count"] -= 1
        self.code(1)
        self.setUp()
        self.get(label="s1-live")["slots"][3]["ref"] = None
        self.code(2)
        self.setUp()
        self.get(label="j2-after-take")["slots"][3].update(self.get(label="j2-live")["slots"][3])
        self.code(1)

    def test_missing_evidence(self):
        self.p["visits"].pop("A3")
        self.code(2)
        self.assertEqual(v.judge([], {})[0], 2)

    def test_peers_and_raw_logs_are_private(self):
        self.assertNotIn("private detail", json.dumps(self.r))
        self.assertIsNone(v.observation("labbot: bot 1 'CL Alder' joins: account 1234567890123456"))
        self.assertIsNone(v.observation("carried: account in game"))
        self.assertEqual(v.observation('carried-lab: {"kind":"join","account":123,"bytes":"private"}'), {"kind": "join"})
        self.assertEqual(v.observation("labbot: bot 4 'someone else' joins: id"), {"foreign": True})
        self.assertEqual(v.observation("carried-lab: {"), {"invalid": True})
        self.assertEqual(v.observation('labbot-lab: {"lab":"storage","type":"left","join":3,"account":5,"key":"k"}'),
                         {"lab": "storage", "type": "left", "join": 3})
        self.assertEqual(v.observation('labbot-lab: {"lab":"kept","digest":"private bytes","world":"","type":"x"}'),
                         {"lab": "kept", "digest": None, "world": "", "type": None})
        for raw in ('labbot-lab: {"lab":"overflow"}', "labbot-lab: {", 'labbot-lab: ["lab"]'):
            self.assertEqual(v.observation(raw), {"invalid": True})
        key = uuid.uuid4()
        self.assertEqual(v.digest(str(key)), hashlib.sha256(key.bytes_le).hexdigest())

    def test_stale_log_or_wrong_port(self):
        with tempfile.TemporaryDirectory() as d:
            path = Path(d) / "log"
            path.write_text("labbot: on (lab port 321, policy any; yes)\ncarried-lab-test: /cl ")
            log = v.KilnLog(path)
            self.assertEqual(log.mark(), 1)
            with path.open("a") as f:
                print("ready (lab bots only)", file=f)
            self.assertEqual(log.mark(), 2)
            v.preflight(log.rows, 321)
            for port, rows in ((322, log.rows), (321, log.rows + [{"off": True}]), (321, log.rows * 2)):
                with self.assertRaises(v.Missing):
                    v.preflight(rows, port)
            path.write_bytes(b"")
            with self.assertRaises(v.Missing):
                log.mark()

    def test_private_staging_and_explicit_driver_paths(self):
        with tempfile.TemporaryDirectory() as d, patch.object(v, "HERE", Path(d) / "labbot"):
            root = Path(d).resolve() / "v1-carry-test"
            kiln = root / "kiln"
            (kiln / "config").mkdir(parents=True)
            (kiln / "sigdb/server.d").mkdir(parents=True)
            (kiln / "sigdb/server.d/fixture.json").write_text("{}")
            (kiln / "sigdb/server.parts.json").write_text(json.dumps(dict(format=1, side="server", files=["fixture.json"])))
            (root / "enshrouded_server.json").write_text(json.dumps(dict(name="Kiln lab v1-carry-test", queryPort=320,
                                                                          saveDirectory="./savegame")))
            (kiln / "kiln.json").write_text('{"policy":"any"}')
            (kiln / "config/network.json").write_text('{"labPort":321}')
            files = {}
            for name, path in v.deployment_files(kiln).items():
                path.parent.mkdir(parents=True, exist_ok=True)
                if not path.exists():
                    path.write_bytes(name.encode())
                files[name] = v.file_hash(path)
            (root / v.STAMP).write_text(json.dumps(dict(commit=BUILD["commit"], archive=BUILD["archive"],
                                                          patch=BUILD["patch"], pair=BUILD["pair"],
                                                          pair_archive=BUILD["pair_archive"], files=files)))
            args = ["--server-dir", str(root), "--port", "321", "--commit", BUILD["commit"],
                    "--archive-sha256", BUILD["archive"], "--patch-sha256", BUILD["patch"],
                    "--stamp-sha256", v.file_hash(root / v.STAMP), "--pair-commit", BUILD["pair"],
                    "--pair-sha256", BUILD["pair_archive"]]
            self.assertEqual(v.main(args + ["--check-deployment"]), 0)
            for extra in ("host/Kiln.Extra.dll", "host/game/server-abc/Kiln.Game.dll", "services/kiln-extra.dll"):
                with self.subTest(extra=extra):
                    path = kiln / extra
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_bytes(b"stale")
                    result = v.main(args + ["--check-deployment"])
                    path.unlink()
                    self.assertEqual(result, 2)
            for index, bad in ((1, "."), (3, "322"), (7, "a" * 64), (13, "9" * 40), (15, "9" * 64)):
                changed = args.copy()
                changed[index] = bad
                self.assertEqual(v.main(changed + ["--check-deployment"]), 2)
            for out in (root / "output", root.parent, Path("relative")):
                self.assertEqual(v.main(args + ["--out", str(out)]), 2)
            (kiln / "config/server-characters.json").write_text('{"enabled":true}')
            self.assertEqual(v.main(args + ["--check-deployment"]), 2)
            (kiln / "config/server-characters.json").write_text('{"enabled":false}')
            self.assertEqual(v.main(args + ["--check-deployment"]), 0)
            (kiln / "mods/extra").mkdir()
            self.assertEqual(v.main(args + ["--check-deployment"]), 2)
            (kiln / "mods/extra").rmdir()
            (kiln / "sigdb/server.parts.json").write_text("{}")
            self.assertEqual(v.main(args + ["--check-deployment"]), 2)

    def test_stamp_and_every_deployed_file(self):
        with tempfile.TemporaryDirectory() as d, patch.object(v, "HERE", Path(d) / "labbot"):
            root = Path(d)
            (root / "kiln/sigdb/server.d").mkdir(parents=True)
            (root / "kiln/sigdb/server.d/parts.json").write_text("{}")
            for name in ("host/Kiln.Permissions.dll", "host/game/server-abc/Kiln.Game.dll", "services/kiln-optional.dll"):
                path = root / "kiln" / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(name.encode())
            paths = v.deployment_files(root / "kiln")
            self.assertTrue({"host/Kiln.Permissions.dll", "host/game/server-abc/Kiln.Game.dll",
                             "services/kiln-optional.dll"} <= paths.keys())
            files = {}
            for name, path in paths.items():
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(name.encode())
                files[name] = hashlib.sha256(path.read_bytes()).hexdigest()
            raw = json.dumps(dict(commit=BUILD["commit"], archive=BUILD["archive"], patch=BUILD["patch"],
                                  pair=BUILD["pair"], pair_archive=BUILD["pair_archive"], files=files)).encode()
            (root / v.STAMP).write_bytes(raw)
            pins = BUILD["commit"], BUILD["patch"], hashlib.sha256(raw).hexdigest(), BUILD["pair"], BUILD["pair_archive"]
            self.assertEqual(v.instrumented(root, *pins)["archive"], BUILD["archive"])
            # A version 5 stamp names no pair: never trusted for this mix.
            old = json.dumps(dict(commit=BUILD["commit"], archive=BUILD["archive"], patch=BUILD["patch"], files=files)).encode()
            (root / v.STAMP).write_bytes(old)
            with self.assertRaises(v.Missing):
                v.instrumented(root, BUILD["commit"], BUILD["patch"], hashlib.sha256(old).hexdigest(), *pins[3:])
            (root / v.STAMP).write_bytes(raw)
            for index in range(5):
                wrong = list(pins)
                wrong[index] = "9" * len(wrong[index])
                with self.assertRaises(v.Missing):
                    v.instrumented(root, *wrong)
            for name, path in paths.items():
                path.write_bytes(b"wrong artifact")
                with self.assertRaises(v.Missing):
                    v.instrumented(root, *pins)
                path.write_bytes(name.encode())


class FinalSaveBindingTests(unittest.TestCase):
    """REVIEW-5's challenges to the binding of each kept logout to its final request, save and publication (bind)."""

    @classmethod
    def setUpClass(cls):
        with tempfile.TemporaryDirectory() as d:
            _, cls.rows, cls.plan = fixture(Path(d) / "kiln.log")

    def setUp(self):
        self.r, self.p = copy.deepcopy((self.rows, self.plan))

    def code(self, expected):
        status, checks = v.judge(self.r, self.p)
        self.assertEqual(status, expected, checks)

    def lab(self, kind, **attrs):
        return only_row([r for r in self.r if r.get("lab") == kind and all(r.get(k) == x for k, x in attrs.items())])

    def a2(self):
        """A2's (bot 4) observations: its final request, the SAVING it bracketed and that save's write."""
        final = self.lab("final", bot=4)
        saving = self.lab("saves", seq=final["to"])
        return final, saving, self.lab("saves", type="written", save=saving["seq"])

    def test_bound_chain_and_both_leave_bits_pass(self):
        status, checks = v.judge(self.r, self.p)
        self.assertEqual(status, 0, checks)
        self.assertEqual(sum(c["check"].endswith(" bound") for c in checks), 4)
        self.assertEqual([c["check"] for c in checks if c["status"] == "observed"],
                         ["A%d final capture leave bit set" % n for n in (1, 2, 3)])

    def test_scripted_departures_stay_inconclusive(self):
        # A refused or coalesced request, a publication before the capture, a retried capture, a competing accepted
        # save and a failed write, at A0 (no carried capture) and at A2. The driver finishes; the judge cannot bind.
        for fault in FAULTS:
            for at in (2, 4):
                with self.subTest(fault=fault, at=at), tempfile.TemporaryDirectory() as d:
                    _, rows, plan = fixture(Path(d) / "kiln.log", fault=fault, at=at)
                    self.assertNotIn("failure", plan)
                    status, checks = v.judge(rows, plan)
                    # A failed write leaves the world revision: A3's next save repeats it, which the capture order
                    # check already rejects.
                    self.assertEqual(status, 1 if (fault, at) == ("failed", 4) else 2, checks)

    def test_missing_retirement_stops_before_slot_reuse(self):
        with tempfile.TemporaryDirectory() as d:
            _, self.r, self.p = fixture(Path(d) / "kiln.log", retire=False)
        self.assertEqual((self.p["failure"], list(self.p["visits"])), ("Missing", ["N1", "A0", "A1"]))
        self.code(2)

    def test_early_retirement_after_a_flagged_batch_passes(self):
        # A flagged final batch retires the join inside its CapturesDone, before the copy and kept rows.
        gone = self.lab("storage", join=4)
        self.r.remove(gone)
        self.r.insert(self.r.index(self.lab("boundary", saving=self.a2()[1]["seq"])) + 1, gone)
        self.code(0)

    def test_values_that_cannot_be_bound_are_inconclusive(self):
        cases = {
            "refused": lambda f, s, w: f.update(accepted=0, refused=1),
            "status": lambda f, s, w: f.update(status=False),
            "not issued": lambda f, s, w: f.update(call=False),
            "no generation": lambda f, s, w: f.update(gen_ok=False),
            "async saving": lambda f, s, w: s.update(flags=2),
            "stale generation": lambda f, s, w: f.update(gen0=f["gen0"] - 1),
            "failed write": lambda f, s, w: w.update(type="failed", result=3),
            "write result": lambda f, s, w: w.update(result=1),
            "write revision": lambda f, s, w: w.update(revision=w["revision"] + 1),
            "other world": lambda f, s, w: w.update(world="f" * 16),
            "event gap": lambda f, s, w: w.update(after=w["after"] + 1, seq=w["seq"] + 1),
        }
        for name, change in cases.items():
            with self.subTest(name):
                self.setUp()
                change(*self.a2())
                self.code(2)

    def test_boundary_and_publication(self):
        for case in ("cancelled", "other save", "published early", "unreadable", "second copy", "copy first", "not final"):
            with self.subTest(case):
                self.setUp()
                final, saving, _ = self.a2()
                boundary = self.lab("boundary", saving=saving["seq"])
                copied = self.lab("copy", bot=4, final=True)
                if case == "cancelled":
                    boundary["cancelled"] = True
                elif case == "other save":
                    boundary["saving"] -= 1
                elif case == "published early":  # an earlier publication consumed the final request
                    boundary["bots"][0]["generation"] += 1
                elif case == "unreadable":
                    boundary["bots"][0]["read"] = False
                elif case == "second copy":  # another version after the request
                    insert_row(self.r, self.p, self.r.index(copied), dict(copied, version=copied["version"] + 1))
                elif case == "copy first":
                    i, j = self.r.index(boundary), self.r.index(copied)
                    self.r[i], self.r[j] = self.r[j], self.r[i]
                else:
                    copied["final"] = False
                self.code(2)

    def test_kept_copy_and_rejoin_upload_must_agree(self):
        for case, expected in (("version", 1), ("generation", 1), ("digest", 1), ("native version", 1),
                               ("native generation", 1), ("no ack", 2), ("no release", 2), ("unconfirmed", 2),
                               ("sent digest", 1), ("sent version", 1), ("not sent", 1), ("sent bytes", 1),
                               ("foreign", 1), ("capture revision", 1), ("plan join", 1), ("retired join", 2),
                               ("retired slot", 2), ("items gap", 2), ("plan version", 2), ("pair pin", 2)):
            with self.subTest(case):
                self.setUp()
                kept, sent = self.lab("kept", bot=4), self.lab("sent", bot=5)
                # A3's kept version is never uploaded: only bind() can compare it with the copy.
                native = only_row([r for r in self.r if r.get("native") == "kept" and r["bot"] == (5 if case == "native version" else 4)])
                if case in ("version", "generation"):
                    kept[case] += 1
                elif case == "digest":
                    kept["digest"] = "1" * 16
                elif case == "native version":
                    native["value"] = str(int(native["value"]) + 1)
                elif case == "native generation":
                    native["generation"] += 1
                elif case in ("no ack", "no release", "unconfirmed"):
                    kept[{"no ack": "acked", "no release": "logged_out", "unconfirmed": "confirmed"}[case]] = False
                elif case.startswith("sent"):
                    key = case.split()[1]
                    sent[key] = "2" * 16 if key == "digest" else sent[key] + 1
                elif case == "not sent":
                    sent["sent"] = False
                elif case == "foreign":
                    sent["bot"] = 4
                elif case == "capture revision":  # the save, its boundary and write at another revision than its capture
                    final, saving, written = self.a2()
                    for row in (saving, written, self.lab("boundary", saving=saving["seq"])):
                        row["revision"] += 50
                elif case == "plan join":
                    self.p["visits"]["A2"]["join"] += 100
                elif case.startswith("retired"):
                    self.lab("storage", join=4)["join" if case == "retired join" else "slot"] += 100
                elif case == "items gap":
                    self.lab("storage", join=4)["type"] = "gap"
                elif case == "plan version":
                    self.p["version"] = 5
                else:
                    self.p["build"]["pair"] = "0" * 40
                self.code(expected)

    def test_unrelated_save_cannot_stand_in(self):
        # Unchanged inventories across an unrelated save: the explicit save's capture or an autosave's agrees on every
        # record, but is no capture of the final request's save.
        explicit = only_row([r for r in self.r if r.get("kind") == "capture" and r["seq"] == 3])
        only_row([r for r in self.r if r.get("kind") == "capture" and r["seq"] == 4])["saves"] = explicit["saves"]
        self.code(2)
        with tempfile.TemporaryDirectory() as d:
            _, self.r, self.p = fixture(Path(d) / "kiln.log", periodic=True)
        self.code(0)
        autosave = only_row([r for r in self.r if r.get("kind") == "capture" and r["seq"] == 4])
        only_row([r for r in self.r if r.get("kind") == "capture" and r["seq"] == 6])["saves"] = autosave["saves"]
        self.code(2)


def only_row(rows):
    assert len(rows) == 1, rows
    return rows[0]


def insert_row(rows, plan, at, row):
    """Insert an observation as if the lab had logged it there: every later plan mark moves on by one."""
    rows.insert(at, row)
    move = lambda i: i + 1 if i >= at else i
    for visit in plan["visits"].values():
        visit.update({k: move(visit[k]) for k in ("start", "leaving", "end") if k in visit})
    plan["marks"] = {k: move(i) for k, i in plan["marks"].items()}
    for action in plan["actions"]:
        action["start"] = move(action["start"])


class RelinkedRejoinTests(unittest.TestCase):
    """Trial 1's A2 read in shape: every saved rejoin relinks the pages. Each read classifies its own pages, and the
    saved places, selections, twins, stamps, plain stacks and maps must still agree."""

    @classmethod
    def setUpClass(cls):
        with tempfile.TemporaryDirectory() as d:
            cls.lab, cls.rows, cls.plan = fixture(Path(d) / "kiln.log", relayout=True)

    def setUp(self):
        self.r, self.p = copy.deepcopy((self.rows, self.plan))

    def get(self, **attrs):
        return next(row for row in self.r if all(row.get(k) == v for k, v in attrs.items()))

    def code(self, expected):
        status, checks = v.judge(self.r, self.p)
        self.assertEqual(status, expected, checks)

    def test_relinked_pages_and_swapped_equipment_cells_pass(self):
        first, second = self.get(label="s1-live"), self.get(label="j2-live")
        self.assertEqual((generic_links(first), generic_links(second)), ([0, 1, 5, 5], [2, 3, 4, 4]))
        self.assertEqual([p["category"] for p in second["inventories"]][0], "Equipment")
        cell = lambda snap, where: int(snap["selected"][where], 16) >> 32
        self.assertEqual([cell(s, w) for s in (first, second) for w in ("Backpack", "ArmourHead")], [0, 1, 1, 0])
        self.assertEqual(self.lab.taken, 3)
        self.code(0)

    def test_page_rank_requires_consistent_root_link_order(self):
        # A3 has only one read. No same-visit comparison can catch a self-contradictory page order here.
        for case in ("reversed main", "split group", "mixed group", "outside setup", "null", "duplicate equipment"):
            with self.subTest(case=case):
                self.setUp()
                snap = self.get(label="j3-live")
                pages, cells = snap["inventories"], snap["slots"]
                if case == "split group":  # Currency appears between two children of the same Virtual link.
                    pages[-2], pages[-1] = pages[-1], pages[-2]
                    cells[-16:] = cells[-8:] + cells[-16:-8]
                else:
                    changes = {"reversed main": {2: 3, 3: 2}, "mixed group": {5: 4}, "outside setup": {5: 16},
                               "null": {2: None}, "duplicate equipment": {1: 0}}[case]
                    for cell in cells:
                        cell["link"] = changes.get(cell["link"], cell["link"])
                self.code(1)

    def test_missing_or_extra_empty_page_on_last_rejoin(self):
        for case in ("backpack", "currency", "extra"):
            with self.subTest(case=case):
                self.setUp()
                snap = self.get(label="j3-live")
                pages, cells = snap["inventories"], snap["slots"]
                if case == "extra":
                    pages.append(dict(inv=999, category="Currency"))
                    cells.extend(dict(inv=999, slot=format(999 | j << 32, "x"), index=j, empty=True,
                                      link=6, category="Currency") for j in range(8))
                else:
                    i = len(pages) - (2 if case == "backpack" else 1)
                    self.assertTrue(all(s["empty"] for s in cells[8 * i:8 * i + 8]))
                    del pages[i]
                    del cells[8 * i:8 * i + 8]
                self.code(1)

    def test_backpack_before_main_keeps_independent_ranks(self):
        snap = self.get(label="j3-live")
        pages, cells = snap["inventories"], snap["slots"]
        # A third layout. Both children of link zero precede main, with Equipment and Currency in between.
        order = [4, 5, 0, 6, 2, 1, 3]
        snap["inventories"] = [pages[i] for i in order]
        snap["slots"] = [dict(s, link=link) for i, link in zip(order, [0, 0, 1, 2, 3, 4, 5])
                         for s in cells[8 * i:8 * i + 8]]
        self.code(0)

    def test_swapped_equal_swords_after_relink_do_not_pass(self):
        snap = self.get(label="j2-live")
        main, _ = v.layout(snap)
        a, b = [8 * i + 3 for i in main]
        self.assertEqual(snap["slots"][a]["item"], snap["slots"][b]["item"])
        exchange(snap, a, b)
        self.code(1)

    def test_genuine_page_permutation_fails(self):
        # The driver stops at A2: the rebuilt main pages hold each other's contents.
        with tempfile.TemporaryDirectory() as d:
            _, self.r, self.p = fixture(Path(d) / "kiln.log", relayout=True, permute=True)
        self.assertEqual((self.p["failure"], list(self.p["visits"])[-1]), ("mismatch", "A2"))
        self.code(1)
        # The judge alone: A3's main pages rebuilt in each other's place.
        self.setUp()
        snap = self.get(label="j3-live")
        main, _ = v.layout(snap)
        for j in range(8):
            exchange(snap, 8 * main[0] + j, 8 * main[1] + j)
        self.code(1)

    def test_misplaced_item_fails(self):
        for label in ("j2-live", "j3-live"):
            with self.subTest(label=label):
                self.setUp()
                snap = self.get(label=label)
                main, extra = v.layout(snap)
                exchange(snap, 8 * extra[0], 8 * main[1] + 7)  # the backpack sword in an empty main cell
                self.code(1)

    def test_missing_or_duplicate_links_fail(self):
        for case in ("missing", "duplicate", "shared", "cell"):
            with self.subTest(case=case):
                self.setUp()
                snap = self.get(label="j2-live")
                main, extra = v.layout(snap)
                if case == "missing":  # no page of the worn backpack after the rejoin
                    snap["slots"] = [s for i, s in enumerate(snap["slots"]) if i // 8 not in extra]
                    snap["inventories"] = [p for i, p in enumerate(snap["inventories"]) if i not in extra]
                    self.assertIn(snap["selected"]["Backpack"], [s["slot"] for s in snap["slots"] if not s["empty"]])
                for cell in snap["slots"][8 * main[1]:8 * main[1] + 8] if case in ("duplicate", "shared") else []:
                    cell["link"] = snap["slots"][8 * (extra[0] if case == "duplicate" else main[0])]["link"]
                if case == "cell":
                    snap["slots"][8 * main[1] + 5]["link"] += 1
                self.code(1)

    def test_stale_selections_fail(self):
        for case in ("swapped", "ranged", "backpack", "empty"):
            with self.subTest(case=case):
                self.setUp()
                snap, old = self.get(label="j2-live"), self.get(label="s1-live")
                chosen = snap["selected"]
                if case == "swapped":  # the selections stayed on the cells the helmet and backpack left
                    chosen["Backpack"], chosen["ArmourHead"] = chosen["ArmourHead"], chosen["Backpack"]
                elif case == "empty":
                    chosen["Backpack"] = next(s["slot"] for s in snap["slots"] if s["empty"])
                else:  # still the cell of the visit before
                    where = "RangedWeapon" if case == "ranged" else "Backpack"
                    self.assertNotEqual(chosen[where], old["selected"][where])
                    chosen[where] = old["selected"][where]
                self.code(1)

    def test_shared_outer_link_is_the_backpack_alone(self):
        # Two distinct pages behind the backpack's Virtual link share its outer link: they are its pages, in read order.
        for label in ("a1-backpack", "j2-live", "j3-live"):
            snap = self.get(label=label)
            main, extra = v.layout(snap)
            self.assertEqual((len(main), len(extra)), (2, 2))
            self.assertEqual(len({snap["slots"][8 * i]["link"] for i in extra}), 1)
            self.assertEqual(len({snap["inventories"][i]["inv"] for i in extra}), 2)
        # A repeated page entity, a shared link that is not the backpack's, or the backpack's pages rebuilt in each
        # other's place is never a pass, the first two also before A1 proved the rule.
        for case in ("a1-backpack", "j2-live", "a1-start", "order"):
            with self.subTest(case=case):
                self.setUp()
                snap = self.get(label="j3-live" if case == "order" else case)
                main, extra = v.layout(snap)
                if case == "a1-start":
                    for cell in snap["slots"][8 * main[1]:8 * main[1] + 8]:
                        cell["link"] = snap["slots"][8 * main[0]]["link"]
                elif case == "order":
                    for j in range(8):
                        exchange(snap, 8 * extra[0] + j, 8 * extra[1] + j)
                else:
                    inv = snap["inventories"][extra[0]]["inv"]
                    snap["inventories"][extra[1]]["inv"] = inv
                    for j, cell in enumerate(snap["slots"][8 * extra[1]:8 * extra[1] + 8]):
                        cell.update(inv=inv, slot=format(inv | j << 32, "x"))
                self.code(1)

    def test_comparisons_still_bind_after_relinking(self):
        for case in ("join", "plain", "take", "rings", "move"):
            with self.subTest(case=case):
                self.setUp()
                if case == "join":
                    self.get(kind="join", join=4)["pairs"][4]["entity"] += 1
                elif case == "plain":
                    self.get(kind="capture", seq=5)["pairs"][5]["record"] = "f" * 16
                elif case == "take":
                    self.get(event="take")["serial"] += 1
                elif case == "rings":
                    chosen = self.get(label="j2-live")["selected"]
                    chosen["Ring0"], chosen["Ring1"] = chosen["Ring1"], chosen["Ring0"]
                else:
                    self.get(event="move")["to"] = self.get(label="j2-live")["slots"][8 * 3 + 1]["slot"]
                self.code(1)


if __name__ == "__main__":
    unittest.main()
