#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline tests of verify_carried_rejoin.py's judge: a synthetic run's kiln.log lines and plan (no lab, no game), the
passing case and each failure it must catch. Mock evidence only: it shows what the judge decides, not what a lab does.

    python3 -I tools/labbot/test_verify_carried_rejoin.py
"""
import copy
import json
import os
import sys
import tempfile
import unittest
import uuid

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import verify_carried_rejoin as v  # noqa: E402

W1, W2 = "1111111111111111", "2222222222222222"
R = {"helmet": "a0a0a0a0a0a0a0a0", "ring": "b1b1b1b1b1b1b1b1", "backpack": "c2c2c2c2c2c2c2c2", "bow": "d3d3d3d3d3d3d3d3",
     "arrows": "e4e4e4e4e4e4e4e4", "sword": "f5f5f5f5f5f5f5f5", "craft": "0606060606060606", "logs": "1717171717171717"}
ITEM = {"helmet": 101, "ring": 102, "backpack": 103, "bow": 104, "arrows": 105, "sword": 106, "craft": 107, "logs": 108}
# where each item sits (link, index, category, place, place index, equipped, count)
LAYOUT = {
    "helmet": (0, 0, "Equipment", "worn", 5, True, 1),
    "ring1": (0, 4, "Equipment", "worn", 10, True, 1),
    "ring2": (0, 5, "Equipment", "worn", 11, True, 1),
    "backpack": (0, 7, "Equipment", "worn", 15, True, 1),
    "bow": (1, 0, "Generic", "main", 0, True, 1),
    "arrows": (1, 1, "Generic", "main", 1, True, 20),
    "sword1": (1, 2, "Generic", "main", 2, False, 1),
    "sword2": (1, 3, "Generic", "main", 3, False, 1),
    "logs": (1, 4, "Generic", "main", 4, False, 37),
    "craft": (3, 0, "Generic", "extra", 0, False, 1),
}
PLAIN = ("arrows", "logs")


def kind(name):
    return name.rstrip("12")


def slots(entities, backpack=True, gone=()):
    """A snapshot's slots: links 0 (Equipment), 1-2 (main), 3 (the backpack, when equipped)."""
    out = []
    links = [(0, "Equipment"), (1, "Generic"), (2, "Generic")] + ([(3, "Generic")] if backpack else [])
    held = {(LAYOUT[n][0], LAYOUT[n][1]): n for n in entities if n not in gone}
    for link, cat in links:
        for i in range(8):
            s = {"slot": f"{link:x}{i:02x}", "inv": 900 + link, "index": i, "category": cat, "empty": True, "link": link}
            n = held.get((link, i))
            if n:
                lk, ix, c, _, _, eq, count = LAYOUT[n]
                s.update(empty=False, item=ITEM[kind(n)], name=kind(n), count=count, entity=0 if n in PLAIN else entities[n], equipped=eq,
                         gear=n not in PLAIN, ref=None, moveMark="0")
            out.append(s)
    return out


def pairs(entities, gone=(), shift=()):
    out = []
    for n, (_, _, _, place, index, _, count) in LAYOUT.items():
        if n in gone:
            continue
        index -= sum(1 for g in shift if LAYOUT[g][3] == place and LAYOUT[g][4] < index)
        out.append({"place": place, "index": index, "ambiguous": False, "item": ITEM[kind(n)], "count": count,
                    "entity": 0 if n in PLAIN else entities[n], "slot": LAYOUT[n][1], "record": R[kind(n)]})
    return out


class Run:
    """The lines a lab run writes, in order, and its plan. hooks[name](obj) may change an object before it is written."""

    def __init__(self, hooks=None):
        self.hooks = hooks or {}
        self.lines, self.plan = [], {"version": 1, "bots": {}, "snaps": {}, "marks": {}, "roles": {}, "actions": [], "steps": [],
                                     "prereq": []}

    def h(self, name, obj):
        f = self.hooks.get(name)
        if f:
            r = f(obj)  # a hook changes obj in place, or returns a replacement dict (False: the line is not written)
            obj = r if isinstance(r, dict) or r is False else obj
        return obj

    def add(self, text):
        self.lines.append(f"[2026-12-20 06:00:00.000] [I] {text}")
        return len(self.lines) - 1

    def cl(self, name, obj):
        obj = self.h(name, obj)
        return None if obj is False else self.add("[kiln.saves] carried-lab: " + json.dumps(obj, separators=(",", ":")))

    def snap(self, label, sl):
        o = self.h("snap:" + label, {"event": "snap", "label": label, "entity": 0, "generic": 24, "available": 24,
                                     "inventories": [], "slots": sl})
        self.plan["snaps"][label] = self.add("[carried-lab-test] carried-lab: " + json.dumps(o, separators=(",", ":")))

    def bot(self, key, bid, name, entity=None, keep=False, saved=False, version=None, refused=None):
        rec = {"key": key, "id": bid, "name": name, "keep": keep or saved, "saved": saved, "start": len(self.lines)}
        self.plan["bots"][key] = rec
        if refused:
            self.add(f"[kiln.labbot] labbot: bot {bid} '{name}': saved character refused ({refused}): why")
            rec.update(phase="Failed", reason=f"saved character refused ({refused}): why", end=len(self.lines))
            if "phase" in self.hooks.get("refused-in-game", {}).get(key, ""):
                self.add(f"[kiln.labbot] labbot: bot {bid} '{name}' Loading -> InGame (slot 0, machine 0x1, player 0x1, entity 9, record state 1)")
            return rec
        self.add(f"[kiln.labbot] labbot: bot {bid} '{name}' joins: slot 0, machine 1 (0x1), player 0x1, user group 0x1, account 0123456789abcdef")
        if keep or saved:
            what = f"its kept character (save version {version}, 9000 upload bytes)" if saved else "a new character"
            self.add(f"[kiln.labbot] labbot: bot {bid} '{name}' is {what} and keeps its character saves in this process's memory only (lab)")
        self.add(f"[kiln.labbot] labbot: bot {bid} '{name}' Spawning -> InGame (slot 0, machine 0x1, player 0x1, entity {entity}, record state 1)")
        rec.update(phase="InGame", entity=entity, digest="abcd1234", reason="in game")
        return rec

    def end(self, key, kept=None, why=None):
        rec = self.plan["bots"][key]
        self.add(f"[kiln.labbot] labbot: bot {rec['id']} '{rec['name']}' InGame -> Left (slot 0, machine 0x1, player 0x1, entity 0, record state 0)")
        if kept is not None:
            self.add(f"[kiln.labbot] labbot: bot {rec['id']} '{rec['name']}' kept its final save for a saved rejoin: version {kept}, generation 1, "
                     "900 entity bytes, 3 knowledge pairs, 9000 upload bytes (memory only)")
        if why:
            self.add(f"[kiln.labbot] labbot: bot {rec['id']} '{rec['name']}' keeps no saved character ({why}): it dropped")
        rec["end"] = len(self.lines)

    def capture(self, name, ents, witness, player, gone=(), shift=()):
        return self.cl(name, {"kind": "capture", "id": 5, "ok": True, "complete": True, "reason": 0, "join": 3, "seq": 5, "witness": witness,
                              "character": "abcd1234", "player": player, "pairs": pairs(ents, gone, shift)})

    def join(self, name, cap_ents, new_ents, witness, player, gone=(), shift=()):
        ps = [dict(p) for p in pairs(cap_ents, gone, shift) if p["entity"]]
        names = [n for n in LAYOUT if n not in gone and n not in PLAIN]
        for p, n in zip(ps, names):
            p["entity"] = new_ents[n]
            p["ambiguous"] = kind(n) == "ring"
        return self.cl(name, {"kind": "join", "id": 9, "ok": True, "complete": True, "reason": 0, "join": 9, "seq": 0, "witness": witness,
                              "character": "abcd1234", "player": player, "pairs": ps})

    def build(self):
        P = self.plan
        self.add("[kiln.labbot] labbot: bots take machine indices 1 to 15")
        self.add("[carried-lab-test] carried-lab-test: /cl ready (lab bots only)")
        self.bot("N1", 1, "CL Never", saved=True, refused="missing")
        # A1: fresh keeping join, items, save s1, logout (kept version 7)
        e1 = {n: 10 + i for i, n in enumerate(LAYOUT)}
        self.bot("A1", 2, "CL Alder", entity=100, keep=True)
        self.cl("a1-join-miss", {"kind": "join", "id": 0, "ok": False, "why": "the player has no join kiln.items read"})
        self.snap("a1-start", slots({}, backpack=False))
        self.snap("a1-backpack", slots({"backpack": e1["backpack"]}))
        self.snap("s1-live", slots(e1))
        P["roles"]["sword"] = [{"entity": e1["sword1"], "item": ITEM["sword"], "count": 1}, {"entity": e1["sword2"], "item": ITEM["sword"], "count": 1}]
        P["roles"]["bow"] = [{"entity": e1["bow"], "item": ITEM["bow"], "count": 1}]
        P["roles"]["arrows"] = [{"entity": 0, "item": ITEM["arrows"], "count": 20}]
        P["equipped"] = {"Backpack": "backpack", "Ring0": "ring", "Ring1": "ring", "ArmourHead": "helmet", "RangedWeapon": "bow",
                         "Arrow": "arrows"}
        P["marks"]["s1-save"] = len(self.lines)
        self.capture("c1", e1, W1, 100)
        self.cl("save1", {"event": "save", "token": "t20", "ok": True, "revision": 3, "error": None})
        self.capture("c1-final", e1, W1, 100)
        self.end("A1", kept=7)
        # A2: saved rejoin, take sword1, save s2, logout (kept version 9)
        e2 = {n: 40 + i for i, n in enumerate(LAYOUT)}
        self.bot("A2", 3, "CL Alder", entity=200, saved=True, version=self.hooks.get("upload-version", 7))
        self.join("j2", e1, e2, W1, 200)
        self.add("[kiln.saves] carried: CL Alder character <guid> in game; imports allowed; join pairs 8")
        self.snap("j2-live", slots(e2))
        self.cl("take", {"event": "take", "token": "t21", "ok": True, "message": "", "done": 1, "item": ITEM["sword"]})
        P["removed"] = {"entity": e2["sword1"], "place": ["main", 2], "position": [1, 2], "item": ITEM["sword"]}
        self.snap("j2-after-take", slots(e2, gone=("sword1",)))
        P["marks"]["s2-save"] = len(self.lines)
        self.capture("c2", e2, W2, 200, gone=("sword1",), shift=("sword1",))
        self.capture("c2-final", e2, W2, 200, gone=("sword1",), shift=("sword1",))
        self.end("A2", kept=9)
        # A3: saved rejoin after the removal
        e3 = {n: 70 + i for i, n in enumerate(LAYOUT)}
        self.bot("A3", 4, "CL Alder", entity=300, saved=True, version=9)
        self.join("j3", e2, e3, W2, 300, gone=("sword1",), shift=("sword1",))
        self.snap("j3-live", slots(e3, gone=("sword1",)))
        self.end("A3", kept=11)
        # B: a keeping join that drops, then its saved join is refused (incomplete)
        self.bot("B1", 5, "CL Birch", entity=400, keep=True)
        self.end("B1", why="incomplete")
        self.bot("B2", 6, "CL Birch", saved=True, refused="incomplete")
        # A4: a fresh ordinary join (stale), A5 refused
        self.bot("A4", 7, "CL Alder", entity=500)
        if "a4-map" in self.hooks:
            self.cl("a4-map", {"kind": "join", "id": 11, "ok": True, "complete": True, "reason": 0, "join": 11, "seq": 0, "witness": W1,
                               "character": "abcd1234", "player": 500, "pairs": []})
        self.end("A4")
        self.bot("A5", 8, "CL Alder", saved=True, refused="stale")
        P["steps"] = [{"step": "everything", "ok": True}]
        self.lines = [v.redact(ln) for ln in self.lines]
        return self.lines, self.plan


def judge(**hooks):
    lines, plan = Run(hooks).build()
    code, checks = v.judge(lines, plan)
    return code, {c["id"]: c for c in checks}


def pair_at(obj, place, index):
    return next(p for p in obj["pairs"] if p["place"] == place and p["index"] == index)


class JudgeTests(unittest.TestCase):
    def assertStatus(self, checks, cid, status):
        self.assertIn(cid, checks, sorted(checks))
        self.assertEqual(checks[cid]["status"], status, checks[cid])

    def test_passing_run(self):
        code, checks = judge()
        bad = {k: c for k, c in checks.items() if c["status"] not in ("pass", "observed")}
        self.assertEqual(bad, {})
        self.assertEqual(code, v.EXIT_PASS)
        for cid in ("neg.missing", "neg.incomplete", "neg.stale", "neg.fresh-A1", "neg.fresh-A4", "s1.entities", "s1.references",
                    "s1.plain-stacks", "j2.witness", "j2.records", "j2.ambiguity", "j2.plain-missing", "j2.rebuilt", "s2.removed",
                    "j3.removed-empty", "j3.rebuilt", "coverage", "j2.saved-login", "j2.production-line"):
            self.assertStatus(checks, cid, "pass")

    def test_a_witness_that_differs_fails(self):
        code, checks = judge(j2=lambda o: o.update(witness="9" * 16))
        self.assertEqual(code, v.EXIT_FAIL)
        self.assertStatus(checks, "j2.witness", "fail")

    def test_a_record_hash_that_differs_fails(self):
        code, checks = judge(j2=lambda o: pair_at(o, "worn", 5).update(record="7" * 16))
        self.assertStatus(checks, "j2.records", "fail")

    def test_worn_twins_must_be_ambiguous_and_list_twins_not(self):
        _, checks = judge(j2=lambda o: [p.update(ambiguous=False) for p in o["pairs"]])
        self.assertStatus(checks, "j2.ambiguity", "fail")
        _, checks = judge(j2=lambda o: pair_at(o, "main", 2).update(ambiguous=True))
        self.assertStatus(checks, "j2.ambiguity", "fail")

    def test_a_plain_stack_with_a_join_pair_fails(self):
        def add(o):
            o["pairs"].append({"place": "main", "index": 4, "ambiguous": False, "item": ITEM["logs"], "count": 37, "entity": 99,
                               "slot": 4, "record": R["logs"]})
        _, checks = judge(j2=add)
        self.assertStatus(checks, "j2.plain-missing", "fail")
        self.assertStatus(checks, "j2.rebuilt-set", "fail")

    def test_a_missing_rebuilt_pair_fails(self):
        _, checks = judge(j2=lambda o: o.update(pairs=[p for p in o["pairs"] if p["place"] != "extra"]))
        self.assertStatus(checks, "j2.rebuilt-set", "fail")

    def test_a_capture_place_that_is_not_the_live_slots_fails(self):
        code, checks = judge(c1=lambda o: pair_at(o, "extra", 0).update(place="main", index=7))
        self.assertEqual(code, v.EXIT_FAIL)
        self.assertStatus(checks, "s1.entities", "fail")

    def test_a_capture_entity_that_is_not_the_live_items_fails(self):
        _, checks = judge(c1=lambda o: pair_at(o, "worn", 5).update(entity=5555))
        self.assertStatus(checks, "s1.entities", "fail")

    def test_a_worn_pair_for_a_reference_selection_fails(self):
        def worn_bow(o):
            p = pair_at(o, "main", 0)
            p.update(place="worn", index=12)
        _, checks = judge(c1=worn_bow)
        self.assertStatus(checks, "s1.references", "fail")

    def test_a_removed_item_still_captured_fails(self):
        def keep_it(o):
            o["pairs"].append({"place": "main", "index": 9, "ambiguous": False, "item": ITEM["sword"], "count": 1, "entity": 40 + list(LAYOUT).index("sword1"),
                               "slot": 2, "record": R["sword"]})
        _, checks = judge(**{"c2-final": keep_it})
        self.assertStatus(checks, "s2.removed", "fail")

    def test_a_rebuilt_item_in_another_slot_fails(self):
        def moved(o):
            for s in o["slots"]:
                if s["link"] == 0 and s["index"] == 0:
                    helmet = dict(s)
                    s.update(empty=True)
                    for k in ("item", "name", "count", "entity", "equipped", "gear", "ref", "moveMark"):
                        s.pop(k, None)
            for s in o["slots"]:
                if s["link"] == 0 and s["index"] == 1:
                    s.update({k: helmet[k] for k in ("item", "name", "count", "entity", "equipped", "gear", "ref", "moveMark")}, empty=False)
        _, checks = judge(**{"snap:j2-live": moved})
        self.assertStatus(checks, "j2.rebuilt", "fail")

    def test_a_fresh_login_with_a_join_map_fails(self):
        code, checks = judge(**{"a4-map": None})
        self.assertEqual(code, v.EXIT_FAIL)
        self.assertStatus(checks, "neg.fresh-A4", "fail")

    def test_a_refused_join_that_came_in_game_fails(self):
        code, checks = judge(**{"refused-in-game": {"N1": "phase"}})
        self.assertStatus(checks, "neg.missing", "fail")

    def test_an_upload_of_another_save_version_fails(self):
        _, checks = judge(**{"upload-version": 6})
        self.assertStatus(checks, "j2.saved-login", "fail")

    def test_no_instrumented_lines_is_inconclusive(self):
        lines, plan = Run().build()
        lines = [ln for ln in lines if '"kind"' not in ln]
        code, checks = v.judge(lines, plan)
        self.assertEqual(code, v.EXIT_INCONCLUSIVE)
        self.assertEqual({c["id"]: c["status"] for c in checks}["pre.instrumented"], "inconclusive")

    def test_saved_rejoins_off_is_inconclusive(self):
        lines, plan = Run().build()
        lines.insert(0, "[I] [kiln.labbot] labbot: saved rejoins off (saved characters need a verified dedicated server build); ordinary joins are not affected")
        plan = copy.deepcopy(plan)
        code, checks = v.judge(lines, plan)
        self.assertEqual(code, v.EXIT_INCONCLUSIVE)

    def test_an_incomplete_run_is_inconclusive_not_passed(self):
        lines, plan = Run().build()
        plan["steps"].append({"step": "equip the backpack", "ok": False, "error": "cl equip: Refused"})
        code, checks = v.judge(lines, plan)
        self.assertEqual(code, v.EXIT_INCONCLUSIVE)

    def test_a_failed_optional_step_is_reported_not_counted(self):
        lines, plan = Run().build()
        plan["steps"].append({"step": "select the arrows", "ok": False, "optional": True, "error": "cl equip: Refused"})
        code, checks = v.judge(lines, plan)
        self.assertEqual(code, v.EXIT_PASS)
        self.assertEqual({c["id"]: c["status"] for c in checks}["run.optional-steps"], "observed")

    def test_no_reference_selection_is_a_coverage_gap(self):
        lines, plan = Run().build()
        plan["equipped"] = {k: r for k, r in plan["equipped"].items() if k not in ("RangedWeapon", "Arrow")}
        code, checks = v.judge(lines, plan)
        self.assertEqual(code, v.EXIT_INCONCLUSIVE)
        self.assertEqual({c["id"]: c["status"] for c in checks}["coverage"], "inconclusive")

    def test_a_reference_selection_in_an_equipment_slot_fails(self):
        def bow_in_equipment(o):
            for s in o["slots"]:
                if s["link"] == 1 and s["index"] == 0:
                    s["category"] = "Equipment"
        _, checks = judge(**{"snap:s1-live": bow_in_equipment})
        self.assertStatus(checks, "s1.references", "fail")

    def test_a_missing_backpack_place_is_a_coverage_gap(self):
        lines, plan = Run().build()
        lines[plan["snaps"]["a1-backpack"]] = lines[plan["snaps"]["a1-start"]].replace('"a1-start"', '"a1-backpack"')
        code, checks = v.judge(lines, plan)
        self.assertNotEqual(code, v.EXIT_PASS)
        self.assertEqual({c["id"]: c["status"] for c in checks}["coverage"], "inconclusive")


class HelperTests(unittest.TestCase):
    def test_redact_drops_ids_and_keeps_hashes(self):
        g = "00112233-4455-6677-8899-aabbccddeeff"
        self.assertNotIn(g, v.redact(f"carried: CL Alder character {g} in game"))
        self.assertNotIn("0123456789abcdef", v.redact("labbot: bot 2 'CL Alder' joins: account 0123456789abcdef"))
        line = 'carried-lab: {"witness":"0123456789abcdef"}'
        self.assertEqual(v.redact(line), line)

    def test_digest_is_of_dotnet_guid_bytes(self):
        g = uuid.UUID("00112233-4455-6677-8899-aabbccddeeff")
        self.assertEqual(g.bytes_le.hex(), "33221100554477668899aabbccddeeff")  # Guid.ToByteArray() order
        self.assertEqual(len(v.digest(str(g))), 8)

    def test_backpack_links_are_the_links_that_appeared(self):
        before = {"slots": slots({}, backpack=False)}
        after = {"slots": slots({}, backpack=True)}
        self.assertEqual(v.backpack_links(before, after), {3})

    def test_judge_cli_writes_the_verdict(self):
        lines, plan = Run().build()
        with tempfile.TemporaryDirectory() as d:
            with open(os.path.join(d, "lines.log"), "w", encoding="utf-8") as f:
                f.write("\n".join(lines) + "\n")
            with open(os.path.join(d, "plan.json"), "w", encoding="utf-8") as f:
                json.dump(plan, f)
            self.assertEqual(v.main(["--judge", d]), v.EXIT_PASS)
            with open(os.path.join(d, "verdict.json"), encoding="utf-8") as f:
                self.assertEqual(json.load(f)["verdict"], "pass")
            self.assertTrue(os.path.isfile(os.path.join(d, "VERDICT.md")))

    def test_the_log_reader_keeps_relevant_lines_across_reads(self):
        with tempfile.TemporaryDirectory() as d:
            p = os.path.join(d, "kiln.log")
            with open(p, "w", encoding="utf-8") as f:
                f.write("noise\nlabbot: bot 1 'X' Free -> Connecting\npartial carried-lab: {")
            log = v.KilnLog(p)
            self.assertEqual(log.mark(), 1)
            with open(p, "a", encoding="utf-8") as f:
                f.write('"kind":"join","ok":false}\n')
            self.assertEqual(log.mark(), 2)
            self.assertEqual(v.cl_json(log.lines[1])["kind"], "join")


if __name__ == "__main__":
    unittest.main()
