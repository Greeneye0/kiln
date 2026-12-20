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

BUILD = dict(commit="a" * 40, stamp="b" * 64, patch="c" * 64, archive="d" * 64)
# Test fixture positions: two generic pages, one equipment page, then two pages at one virtual link.
SLOTS = {"backpack": 16, "helmet": 17, "Ring0": 18, "Ring1": 19, "bow": 0,
         "sword1": 3, "sword2": 11, "craft": 24, "logs": 1, "arrows": 12}
TYPES = dict(backpack=60, helmet=50, ring=40, bow=30, sword=20, craft=10, logs=99, arrows=98)


class PeerError(Exception):
    pass


class FakeLab:
    LabBotError = PeerError

    def __init__(self, path, swap=False, auto=False, in_bag=False, periodic=False):
        self.path, self.swap = path, swap
        self.auto, self.in_bag = auto, in_bag
        self.periodic = periodic
        self.id = self.revision = self.ordinal = 0
        self.active = False
        self.taken = None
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

    def leave(self, drop=False, timeout=90):
        self.native(" leaves (drop)" if drop else " leaves (logout)")
        if self.id in (3, 4, 5):
            self.carried("capture", True)
        if drop:
            self.native(" keeps no saved character (incomplete): dropped")
        elif self.id != 6:
            self.native(" kept its final save for a saved rejoin: version %d, generation 1, 100 entity bytes" % self.id)
        self.native(" leaving -> left: logged out (slot 15, machine 0x1, player 0x2, entity 16, record state 0)")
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

    def cell(self, pos):
        return format((self.id * 10 + pos // 8) | (pos % 8 << 32), "x")

    def inventory(self):
        return [dict(slot=self.cell(i), **s) for i, s in self.slots.items()]

    def command(self, line):
        _, op, *args, token = line.split()
        o = dict(event=op, bot=self.id)
        if op == "snap":
            cats = ["Generic", "Generic", "Equipment"]
            if "Backpack" in self.selected:
                cats += ["Generic", "Generic"]
            pages = [dict(inv=self.id * 10 + i, category=c) for i, c in enumerate(cats)]
            cells = [dict(slot=self.cell(i), index=i % 8, link=min(3, i // 8), empty=i not in self.slots,
                          **pages[i // 8], **self.slots.get(i, {})) for i in range(8 * len(pages))]
            self.emit(dict(**o, slots=cells, inventories=pages, label=token, entity=16,
                           selected={k: self.cell(pos) for k, pos in self.selected.items()}))
            if self.periodic and token in ("s1-live", "j2-live"):
                self.carried("capture")
            return dict(found=True, done=True, output=[f"cl snap {token}: {len(cells)} slots logged"])
        o.update(token=token, ok=True)
        if op == "save":
            self.carried("capture")
            o["revision"] = self.revision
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
        return dict(found=True, done=True, output=[f"cl {op} {token} started"])

    def carried(self, kind, left=False):
        # Fixture records from the independent known layout. The plain log stack occupies main record 1.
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
        self.emit(dict(kind=kind, id=self.id if join else seq, player=16, slot=15, revision=seq,
                       seq=seq, tag=seq, left=left, ok=True, complete=True, reason=0, join=self.id,
                       witness=format(len(self.slots) + 1, "016x"), character=v.CHARACTER, pairs=pairs))


def fixture(path, swap=False, **options):
    lab = FakeLab(path, swap, **options)
    log, plan = v.KilnLog(path), v.prepare(321, BUILD)
    with patch.object(v, "digest", return_value=v.CHARACTER), patch.object(v.time, "sleep"), \
            patch.object(v.time, "monotonic", side_effect=range(0, 100000, 10)):
        v.Scenario(lab, log, plan, lab).run()
    return lab, log.rows, plan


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

    def test_absent_final_capture(self):
        self.get(kind="capture", seq=2)["left"] = False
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
                                                          patch=BUILD["patch"], files=files)))
            args = ["--server-dir", str(root), "--port", "321", "--commit", BUILD["commit"],
                    "--archive-sha256", BUILD["archive"], "--patch-sha256", BUILD["patch"],
                    "--stamp-sha256", v.file_hash(root / v.STAMP)]
            self.assertEqual(v.main(args + ["--check-deployment"]), 0)
            for extra in ("host/Kiln.Extra.dll", "host/game/server-abc/Kiln.Game.dll", "services/kiln-extra.dll"):
                with self.subTest(extra=extra):
                    path = kiln / extra
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_bytes(b"stale")
                    result = v.main(args + ["--check-deployment"])
                    path.unlink()
                    self.assertEqual(result, 2)
            for index, bad in ((1, "."), (3, "322"), (7, "a" * 64)):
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
            raw = json.dumps(dict(commit=BUILD["commit"], archive=BUILD["archive"], patch=BUILD["patch"], files=files)).encode()
            (root / v.STAMP).write_bytes(raw)
            pins = BUILD["commit"], BUILD["patch"], hashlib.sha256(raw).hexdigest()
            self.assertEqual(v.instrumented(root, *pins)["archive"], BUILD["archive"])
            for index in range(3):
                wrong = list(pins)
                wrong[index] = "9" * len(wrong[index])
                with self.assertRaises(v.Missing):
                    v.instrumented(root, *wrong)
            for name, path in paths.items():
                path.write_bytes(b"wrong artifact")
                with self.assertRaises(v.Missing):
                    v.instrumented(root, *pins)
                path.write_bytes(name.encode())


if __name__ == "__main__":
    unittest.main()
