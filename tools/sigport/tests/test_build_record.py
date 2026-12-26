# SPDX-License-Identifier: MIT
"""build_record tests: record format 2 on a synthetic exe and sigdb, --refresh, apply, check, and check on the
repository's own records (a sigdb name added without a refresh turns this red).

    python3 -m unittest discover -s tools/sigport/tests -v
"""
import contextlib
import copy
import io
import json
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE))

import build_record as br  # noqa: E402
from test_sigport import DEFS, build_pe, caller, filler, target  # noqa: E402

# A .d file: a symbol on the caller whose pattern captures a symbol and a constant nobody defines as a key, a probe,
# and a feature on the captured symbol.
EXTRA = {
    "format": 1, "side": "server", "comment": "test fragment",
    "symbols": {
        "extra/CallSite": {"find": [{"pattern": "B8 {extra/answer:d32} 89 44 24 20 E8 {extra/Target:rel32}"}]},
        "@extra/CallSite.fields": {"find": [{"scope": {"symbol": "extra/CallSite", "size": 32},
                                             "pattern": "89 44 24 20 E8"}]},
    },
    "features": {"extra.target": {"symbols": ["extra/Target"], "constants": ["extra/answer"]}},
}


def run(argv):
    out = io.StringIO()
    with redirect_stdout(out):
        rc = br.main(argv)
    return rc, out.getvalue()


class Fixture(unittest.TestCase):
    """A synthetic exe and sigdb (no tests of its own)."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        d = self.d = Path(self.tmp.name)
        self.symbols = d / "symbols"
        self.builds = d / "builds"
        (self.symbols / "server.d").mkdir(parents=True)
        (self.symbols / "server.json").write_text(json.dumps(DEFS, indent=2) + "\n")
        self.write_extra(EXTRA)
        self.exe = d / "server.exe"
        build_pe(self.exe, [(filler(1), True), (target(0xE15DC0, 0x20, field_disp8=0x10), True), (filler(2), True),
                            (caller(1), True)])
        self.common = ["--symbols", str(self.symbols), "--builds", str(self.builds)]

    def tearDown(self):
        self.tmp.cleanup()

    def write_extra(self, doc):
        (self.symbols / "server.d" / "extra.json").write_text(json.dumps(doc, indent=2) + "\n")

    def new_record(self, *extra):
        rc, out = run(["server", str(self.exe), "--steam-build", "100"] + self.common + list(extra))
        self.assertEqual(rc, 0, out)
        self.path = next((self.builds / "server").glob("*.json"))
        return json.loads(self.path.read_text())

    def check(self):
        # the repository's must-port names are not in this fixture's sigdb: an empty list (test_must_port.py has its own)
        empty = self.d / "no-must-port.json"
        empty.write_text(json.dumps({"format": 1, "names": []}))
        return run(["check", "server"] + self.common + ["--must-port", str(empty)])

    def lab_result(self, rec, services, failed=0):
        """A result file as collect writes it, with the values the core would report for this record."""
        values = {"symbols": {}, "constants": {}, "features": {}}
        for e in rec["services"].values():
            for section in br.SECTIONS:
                for name, level in e[section].items():
                    ok = level != "unresolved"
                    if section == "features" or name.startswith("@"):
                        values[section][name] = ok
                    else:
                        values[section][name] = rec[section][name] if ok else False
        return {"result": 1, "kind": "lab", "side": "server", "sha256": rec["sha256"], "kiln": "0.0.0-test",
                "date": "2026-01-02", "boot": "b1", "lab": "mylab", "policy": "any", "boot_complete": True,
                "core_errors": [], "values": values,
                "services": {s: {"loaded": True, "loaded_line": "x",
                                 "tests": {f"{s}-test": {"passed": 5, "failed": failed, "skipped": 0,
                                                         "finished": True, "fails": ["FAIL a: b"] if failed else []}}}
                             for s in services}}

    def apply(self, *results):
        files = []
        for i, r in enumerate(results):
            p = self.d / f"result{i}.json"
            p.write_text(json.dumps(r))
            files.append(str(p))
        return run(["apply"] + files + ["--record", str(self.path)])

class Synthetic(Fixture):
    def test_fresh_record_lists_every_declared_name(self):
        rec = self.new_record()
        self.assertEqual(rec["record"], 2)
        self.assertFalse(rec["verified"])
        core, extra = rec["services"]["core"], rec["services"]["extra"]
        self.assertEqual(set(core["symbols"]), {"GetThing", "@GetThing.fields", "Caller"})
        self.assertEqual(set(core["constants"]), {"world.storage", "thing.field"})
        # captured-only names belong to the file whose pattern captures them; the probe is listed too
        self.assertEqual(set(extra["symbols"]), {"extra/CallSite", "@extra/CallSite.fields", "extra/Target"})
        self.assertEqual(set(extra["constants"]), {"extra/answer"})
        self.assertEqual(set(extra["features"]), {"extra.target"})
        self.assertEqual(rec["declared"], {"symbols": 6, "constants": 3, "features": 2})
        for e in rec["services"].values():
            self.assertEqual(e["level"], "static")
            self.assertTrue(all(v == "static" for s in br.SECTIONS for v in e[s].values()))
        self.assertEqual(rec["constants"]["extra/answer"], "0x2a")
        self.assertEqual(rec["symbols"]["extra/Target"], rec["symbols"]["GetThing"])
        rc, out = self.check()
        self.assertEqual(rc, 0, out)
        self.assertIn("6 of 6 symbols listed (5 defined, 1 captured)", out)

    def test_unresolved_name_has_its_reason(self):
        doc = copy.deepcopy(EXTRA)
        doc["symbols"]["extra/Missing"] = {"find": [{"pattern": "DE AD BE EF 01 02"}]}
        self.write_extra(doc)
        rec = self.new_record()
        e = rec["services"]["extra"]
        self.assertEqual(e["symbols"]["extra/Missing"], "unresolved")
        self.assertIn("0 matches", e["unresolved"]["extra/Missing"])
        self.assertEqual(self.check()[0], 0)

    def test_refresh_keeps_levels_and_adds_new_names_at_static(self):
        rec = self.new_record()
        rc, out = self.apply(self.lab_result(rec, ["core", "extra"]))
        self.assertEqual(rc, 0, out)
        rec = json.loads(self.path.read_text())
        self.assertEqual(rec["services"]["extra"]["level"], "lab")
        self.assertEqual(rec["services"]["extra"]["symbols"]["extra/Target"], "lab")
        evidence = rec["services"]["extra"]["evidence"]
        self.assertIn("extra-test 5/0", evidence)
        doc = copy.deepcopy(EXTRA)
        doc["features"]["extra.caller"] = {"symbols": ["Caller"]}
        self.write_extra(doc)
        rc, out = self.check()
        self.assertEqual(rc, 1)
        self.assertIn("missing: feature extra.caller (declared by extra)", out)
        rc, out = run(["server", str(self.exe), "--refresh"] + self.common)
        self.assertEqual(rc, 0, out)
        self.assertIn("added    extra: feature extra.caller (static)", out)
        new = json.loads(self.path.read_text())
        self.assertEqual(new["services"]["extra"]["features"]["extra.caller"], "static")
        self.assertEqual(new["services"]["extra"]["features"]["extra.target"], "lab")
        self.assertEqual(new["services"]["extra"]["level"], "lab")
        self.assertEqual(new["services"]["extra"]["evidence"], evidence)
        self.assertEqual(new["services"]["core"]["symbols"]["GetThing"], "lab")
        self.assertEqual(new["declared"]["features"], 3)
        self.assertEqual(self.check()[0], 0)

    def test_refresh_twice_is_byte_identical_and_keeps_verified_and_note(self):
        self.new_record("--verified", "--note", "ran things")
        self.apply(self.lab_result(json.loads(self.path.read_text()), ["core"]))
        run(["server", str(self.exe), "--refresh"] + self.common)
        first = self.path.read_bytes()
        rc, out = run(["server", str(self.exe), "--refresh"] + self.common)
        self.assertEqual(rc, 0, out)
        self.assertIn("unchanged", out)
        self.assertEqual(self.path.read_bytes(), first)
        rec = json.loads(first)
        self.assertTrue(rec["verified"])
        self.assertEqual(rec["note"], "ran things")
        self.assertEqual(rec["services"]["core"]["level"], "lab")

    def test_refresh_drops_names_sigdb_no_longer_declares(self):
        self.new_record()
        doc = copy.deepcopy(EXTRA)
        del doc["symbols"]["@extra/CallSite.fields"]
        self.write_extra(doc)
        rc, out = run(["server", str(self.exe), "--refresh"] + self.common)
        self.assertEqual(rc, 0, out)
        self.assertIn("dropped  extra: symbol @extra/CallSite.fields", out)
        self.assertNotIn("@extra/CallSite.fields", json.loads(self.path.read_text())["services"]["extra"]["symbols"])

    def test_refresh_refuses_when_a_lab_name_changed(self):
        rec = self.new_record()
        self.apply(self.lab_result(rec, ["extra"]))
        before = self.path.read_bytes()
        doc = copy.deepcopy(EXTRA)
        doc["symbols"]["extra/CallSite"]["find"][0]["pattern"] = "DE AD BE EF 01 02"   # now unresolved
        self.write_extra(doc)
        rc, out = run(["server", str(self.exe), "--refresh"] + self.common)
        self.assertEqual(rc, 1)
        self.assertIn("changed  extra: symbol extra/CallSite: was lab, now unresolved", out)
        self.assertEqual(self.path.read_bytes(), before)
        rc, out = run(["server", str(self.exe), "--refresh", "--demote-changed"] + self.common)
        self.assertEqual(rc, 0, out)
        e = json.loads(self.path.read_text())["services"]["extra"]
        self.assertEqual(e["symbols"]["extra/CallSite"], "unresolved")

    def test_plain_write_refuses_to_drop_lab_levels(self):
        rec = self.new_record()
        self.apply(self.lab_result(rec, ["core"]))
        with redirect_stdout(io.StringIO()), self.assertRaises(SystemExit):
            from contextlib import redirect_stderr
            with redirect_stderr(io.StringIO()):
                br.main(["server", str(self.exe)] + self.common)

    def test_a_failing_test_mod_leaves_the_service_static(self):
        rec = self.new_record()
        rc, out = self.apply(self.lab_result(rec, ["extra"], failed=1))
        self.assertEqual(rc, 1)
        self.assertIn("extra: stays static", out)
        self.assertIn("extra-test 5/1: FAIL a: b", out)
        e = json.loads(self.path.read_text())["services"]["extra"]
        self.assertEqual(e["level"], "static")
        self.assertTrue(all(v == "static" for v in e["symbols"].values()))
        self.assertEqual(e["date"], rec["services"]["extra"]["date"])
        self.assertTrue(e["evidence"].startswith("resolved offline; not lab: lab mylab"), e["evidence"])
        self.assertIn("FAIL a: b", e["evidence"])

    def test_a_value_the_core_resolved_differently_leaves_the_service_static(self):
        rec = self.new_record()
        res = self.lab_result(rec, ["core", "extra"])
        res["values"]["constants"]["extra/answer"] = "0x2b"
        rc, out = self.apply(res)
        self.assertEqual(rc, 1)
        self.assertIn("constant extra/answer: core 0x2b, offline 0x2a", out)
        rec = json.loads(self.path.read_text())
        self.assertEqual(rec["services"]["extra"]["level"], "static")
        self.assertEqual(rec["services"]["core"]["level"], "lab")

    def test_carry_raises_only_names_with_the_same_value(self):
        rec = self.new_record()
        old = {"sha256": rec["sha256"], "side": "server", "symbols": {"GetThing": rec["symbols"]["GetThing"],
                                                                      "Caller": "0x1"},
               "constants": {"world.storage": rec["constants"]["world.storage"]}, "features": {"thing": True}}
        res = br.carry(old, "2025-12-31", "an earlier boot")
        rc, out = self.apply(res)
        self.assertEqual(rc, 0, out)
        core = json.loads(self.path.read_text())["services"]["core"]
        self.assertEqual(core["level"], "lab")
        self.assertEqual(core["date"], "2025-12-31")
        self.assertEqual(core["symbols"]["GetThing"], "lab")
        self.assertEqual(core["symbols"]["Caller"], "static")            # value differs
        self.assertEqual(core["symbols"]["@GetThing.fields"], "static")  # probes are not in the old maps
        self.assertEqual(core["features"]["thing"], "lab")

    def test_bad_level_fails_check(self):
        self.new_record()
        rec = json.loads(self.path.read_text())
        rec["services"]["extra"]["symbols"]["extra/Target"] = "tested"
        self.path.write_text(json.dumps(rec, indent=2) + "\n")
        rc, out = self.check()
        self.assertEqual(rc, 1)
        self.assertIn("extra/Target: level 'tested' is not one of", out)

    def test_a_name_listed_twice_fails_check(self):
        self.new_record()
        rec = json.loads(self.path.read_text())
        rec["services"]["core"]["symbols"]["extra/Target"] = "static"
        self.path.write_text(json.dumps(rec, indent=2) + "\n")
        rc, out = self.check()
        self.assertEqual(rc, 1)
        self.assertIn("listed twice", out)

    def test_check_reads_only_the_newest_build(self):
        self.new_record()
        old = self.builds / "server" / ("0" * 64 + ".json")
        old.write_text(json.dumps({"sha256": "0" * 64, "steam_build": 5, "verified": True, "note": "",
                                   "features": {}, "symbols": {}, "constants": {}}))
        rc, out = self.check()
        self.assertEqual(rc, 0, out)
        self.assertIn("superseded", out)
        # a format-1 record as the newest build fails
        old.write_text(old.read_text().replace('"steam_build": 5', '"steam_build": 500'))
        rc, out = self.check()
        self.assertEqual(rc, 1)
        self.assertIn("record format 1", out)


class Holds(Fixture):
    """The record's "holds" (docs/kiln/sigport.md "Holds"): sigdb features and capability rows the core keeps off on this
    exe although their names resolve. --hold / --unhold on a write or a refresh, kept by every refresh, validated by
    check (on every record: the core applies the holds of whichever record matches the running exe)."""

    def setUp(self):
        super().setUp()
        # the sources a capability name must appear in (a string literal, or `name` in a doc): a stand-in for the tree
        self.src = self.d / "src"
        (self.src / "services").mkdir(parents=True)
        (self.src / "services" / "world.cpp").write_text('report("ai.target", ...); report("tools.actions.add", ...);\n')
        (self.src / "tests").mkdir()
        (self.src / "tests" / "only_in_a_test.cpp").write_text('rep("test.only.row", ...);\n')
        self.common += ["--capability-root", str(self.src)]

    def edit(self, change):
        rec = json.loads(self.path.read_text())
        change(rec)
        self.path.write_text(json.dumps(rec, indent=2) + "\n")

    def refresh(self, *extra):
        return run(["server", str(self.exe), "--refresh"] + self.common + list(extra))

    def check(self):
        empty = self.d / "no-must-port.json"
        empty.write_text(json.dumps({"format": 1, "names": []}))
        return run(["check", "server", "--symbols", str(self.symbols), "--builds", str(self.builds),
                    "--capability-root", str(self.src), "--must-port", str(empty)])

    def test_hold_on_a_new_record(self):
        rec = self.new_record("--hold", "feature:extra.target=the game changed this; Kiln has not re-checked it",
                              "--hold", "capability:ai.target=enemy aggro moved", "--hold", "thing=a bare name: a feature")
        self.assertEqual(rec["holds"], [{"capability": "ai.target", "reason": "enemy aggro moved"},
                                        {"feature": "extra.target",
                                         "reason": "the game changed this; Kiln has not re-checked it"},
                                        {"feature": "thing", "reason": "a bare name: a feature"}], "sorted by name")
        self.assertEqual(list(rec).index("holds"), list(rec).index("note") + 1, "holds sit right after the note")
        self.assertTrue(rec["features"]["extra.target"], "a hold does not change what the offline resolve says")
        rc, out = self.check()
        self.assertEqual(rc, 0, out)
        self.assertIn("3 holds (capability ai.target, feature extra.target, feature thing)", out)

    def test_refresh_keeps_holds_and_adds_and_removes_them(self):
        self.new_record("--verified", "--note", "ran things", "--hold", "feature:thing=why one")
        rc, out = self.refresh()
        self.assertEqual(rc, 0, out)
        self.assertIn("unchanged", out)
        first = self.path.read_bytes()
        self.assertEqual(json.loads(first)["holds"], [{"feature": "thing", "reason": "why one"}])
        rc, out = self.refresh("--hold", "feature:extra.target=why two", "--hold", "feature:thing=why one, reworded",
                               "--hold", "capability:tools.actions.add=why three")
        self.assertEqual(rc, 0, out)
        self.assertIn("hold     feature extra.target: why two", out)
        self.assertIn("hold     capability tools.actions.add: why three", out)
        rec = json.loads(self.path.read_text())
        self.assertEqual(rec["holds"], [{"feature": "extra.target", "reason": "why two"},
                                        {"feature": "thing", "reason": "why one, reworded"},
                                        {"capability": "tools.actions.add", "reason": "why three"}])
        self.assertTrue(rec["verified"])
        self.assertEqual(rec["note"], "ran things")
        second = self.path.read_bytes()
        rc, out = self.refresh()
        self.assertEqual((rc, self.path.read_bytes()), (0, second), "a refresh with no change is byte for byte the same")
        rc, out = self.refresh("--unhold", "thing", "--unhold", "capability:tools.actions.add")
        self.assertEqual(rc, 0, out)
        self.assertIn("unhold   feature thing", out)
        self.assertIn("unhold   capability tools.actions.add", out)
        self.assertEqual(json.loads(self.path.read_text())["holds"], [{"feature": "extra.target", "reason": "why two"}])
        rc, out = self.refresh("--unhold", "feature:extra.target")
        self.assertEqual(rc, 0, out)
        self.assertNotIn("holds", json.loads(self.path.read_text()), "no hold left: no key (absent = none)")
        self.assertEqual(self.check()[0], 0)

    def test_a_hold_survives_apply(self):
        rec = self.new_record("--hold", "feature:thing=why")
        rc, out = self.apply(self.lab_result(rec, ["core"]))
        self.assertEqual(rc, 0, out)
        self.assertEqual(json.loads(self.path.read_text())["holds"], [{"feature": "thing", "reason": "why"}])

    def test_hold_of_a_described_symbol(self):
        doc = copy.deepcopy(EXTRA)
        doc["symbols"]["extra/CallSite"]["sig"] = {"args": []}
        self.write_extra(doc)
        rec = self.new_record("--hold", "feature:sig/extra/CallSite=its arguments moved")
        self.assertEqual(rec["holds"][0]["feature"], "sig/extra/CallSite")
        self.assertEqual(self.check()[0], 0)

    def refused(self, argv):
        err = io.StringIO()
        from contextlib import redirect_stderr
        with redirect_stdout(io.StringIO()), redirect_stderr(err), self.assertRaises(SystemExit) as e:
            br.main(argv)
        self.assertNotEqual(e.exception.code, 0)
        return err.getvalue()

    def test_bad_hold_arguments_are_refused_and_nothing_is_written(self):
        new = ["server", str(self.exe), "--steam-build", "100"] + self.common
        self.assertIn("feature no.such.feature: no feature of this side", self.refused(new + ["--hold", "no.such.feature=why"]))
        self.assertFalse((self.builds / "server").exists() and any((self.builds / "server").iterdir()))
        self.assertIn("[feature:|capability:]NAME=REASON", self.refused(new + ["--hold", "thing"]))
        self.assertIn("no reason", self.refused(new + ["--hold", "thing=  "]))
        self.assertIn("--unhold", self.refused(new + ["--unhold", "thing"]))  # only with --refresh
        self.assertIn("capability thing: a sigdb feature of this side; hold it as feature:thing",
                      self.refused(new + ["--hold", "capability:thing=a row"]))
        self.assertIn("capability ai.targte: no row of that name in Kiln's sources or docs",
                      self.refused(new + ["--hold", "capability:ai.targte=typo"]))
        self.assertIn("capability test.only.row: no row of that name", self.refused(new + ["--hold", "capability:test.only.row=r"]))
        self.assertIn("capability bad name: not a capability name", self.refused(new + ["--hold", "capability:bad name=r"]))
        self.assertIn("feature tools.actions.add: no feature of this side",
                      self.refused(new + ["--hold", "feature:tools.actions.add=a row, not a feature"]))
        self.assertIn("held twice", self.refused(new + ["--hold", "thing=a", "--hold", "feature:thing=b"]))
        self.new_record("--hold", "thing=why")
        before = self.path.read_bytes()
        refresh = ["server", str(self.exe), "--refresh"] + self.common
        self.assertIn("extra.target is not held", self.refused(refresh + ["--unhold", "extra.target"]))
        self.assertIn("capability thing is not held", self.refused(refresh + ["--unhold", "capability:thing"]))
        self.assertIn("both", self.refused(refresh + ["--hold", "thing=x", "--unhold", "thing"]))
        self.assertEqual(self.path.read_bytes(), before)

    def test_plain_write_refuses_to_drop_holds(self):
        self.new_record("--hold", "thing=why")
        self.assertIn("holds", self.refused(["server", str(self.exe)] + self.common))
        self.assertEqual(json.loads(self.path.read_text())["holds"], [{"feature": "thing", "reason": "why"}])

    def test_refresh_keeps_a_hold_sigdb_no_longer_declares_and_check_refuses_it(self):
        self.new_record("--hold", "feature:extra.target=why")
        doc = copy.deepcopy(EXTRA)
        del doc["features"]["extra.target"]
        self.write_extra(doc)
        rc, out = self.refresh()
        self.assertEqual(rc, 0, out)
        self.assertIn("warning: hold feature extra.target: no feature of this side", out)
        self.assertEqual(json.loads(self.path.read_text())["holds"][0]["feature"], "extra.target")
        rc, out = self.check()
        self.assertEqual(rc, 1)
        self.assertIn("hold feature extra.target: no feature of this side", out)

    def test_check_refuses_malformed_holds(self):
        self.new_record()
        cases = [
            ({"feature": "thing"}, "holds is not a list"),
            ([{"feature": "nope", "reason": "r"}], "hold feature nope: no feature of this side"),
            (["thing"], "holds[0] is not an object"),
            ([{"feature": "thing"}], "hold feature thing: no reason"),
            ([{"feature": "thing", "reason": " "}], "hold feature thing: no reason"),
            ([{"reason": "r"}], "holds[0] names neither a feature nor a capability"),
            ([{"feature": "thing", "capability": "ai.target", "reason": "r"}], "holds[0] names a feature and a capability"),
            ([{"feature": 7, "reason": "r"}], "holds[0]: feature is not a string"),
            ([{"feature": "thing", "reason": "r", "side": "client"}], "hold feature thing: unknown key side"),
            ([{"feature": "thing", "reason": "a"}, {"feature": "thing", "reason": "b"}], "hold thing: held twice"),
            ([{"feature": "thing", "reason": "a"}, {"capability": "thing", "reason": "b"}], "hold thing: held twice"),
            ([{"feature": "tools.actions.add", "reason": "a service row"}], "hold feature tools.actions.add: no feature of this side"),
            ([{"capability": "thing", "reason": "r"}], "hold capability thing: a sigdb feature of this side"),
            ([{"capability": "nope.row", "reason": "r"}], "hold capability nope.row: no row of that name"),
            ([{"capability": "bad name", "reason": "r"}], "hold capability bad name: not a capability name"),
        ]
        for holds, line in cases:
            with self.subTest(line=line):
                self.edit(lambda r: r.__setitem__("holds", holds))
                rc, out = self.check()
                self.assertEqual(rc, 1, out)
                self.assertIn(line, out)
        self.edit(lambda r: r.__setitem__("holds", []))
        self.assertEqual(self.check()[0], 0, "an empty list holds nothing and is fine")

    def test_check_validates_holds_of_superseded_records_too(self):
        """The core applies the holds of whichever record matches the running exe, also an older build's."""
        self.new_record()
        old = self.builds / "server" / ("0" * 64 + ".json")
        old.write_text(json.dumps({"sha256": "0" * 64, "steam_build": 5, "verified": True, "note": "",
                                   "holds": [{"feature": "gone.feature", "reason": "r"}],
                                   "features": {}, "symbols": {}, "constants": {}}))
        rc, out = self.check()
        self.assertEqual(rc, 1, out)
        self.assertIn("hold feature gone.feature: no feature of this side", out)


class Qualified(Fixture):
    """The record's "qualified" (docs/kiln/sigport.md "Qualified on this build", since 0.2.0-dev.32.15): what Kiln
    qualified on this exe by name, as data instead of an exe-hash list in a service. Written by the qualify command (no
    exe needed: the record names it), kept by every refresh, validated by check on every record."""

    def setUp(self):
        super().setUp()
        # the code a qualification must be asked for in: KilnApi.feature("qualified/<name>"), or a "qualified/<name>/"
        # prefix a service completes with a value; a test file or a doc does not count
        self.src = self.d / "src"
        (self.src / "services").mkdir(parents=True)
        (self.src / "services" / "tools.cpp").write_text(
            'api->feature(str("qualified/tools.carve")); api->feature(str("qualified/markers.map_pair/" + pair));\n'
            'report("ai.target", ...);\n')
        (self.src / "tests").mkdir()
        (self.src / "tests" / "only_in_a_test.cpp").write_text('feature("qualified/test.only");\n')
        (self.src / "doc.md").write_text("`qualified/doc.only`\n")
        self.common += ["--capability-root", str(self.src)]

    def qualify(self, *extra):
        return run(["qualify", "server", self.sha] + self.common + list(extra))

    def refused(self, argv):
        before = self.path.read_text()
        err = io.StringIO()
        with redirect_stdout(io.StringIO()), contextlib.redirect_stderr(err), self.assertRaises(SystemExit):
            br.main(argv)
        self.assertEqual(self.path.read_text(), before, "nothing is written")
        return err.getvalue()

    def check(self):
        empty = self.d / "no-must-port.json"
        empty.write_text(json.dumps({"format": 1, "names": []}))
        return run(["check", "server", "--symbols", str(self.symbols), "--builds", str(self.builds),
                    "--capability-root", str(self.src), "--must-port", str(empty)])

    def edit(self, change):
        rec = json.loads(self.path.read_text())
        change(rec)
        self.path.write_text(json.dumps(rec, indent=2) + "\n")

    def new(self, *extra):
        rec = self.new_record(*extra)
        self.sha = rec["sha256"]
        return rec

    def test_check_surfaces_qualifications_lost_across_verified_builds(self):
        current = self.new("--verified")
        good = {"level": "static", "date": "2026-12-15", "evidence": "measured"}
        def older(n, names, verified=True):
            p = self.path.with_name(f"{n:064x}.json")
            p.write_text(json.dumps(dict(current, steam_build=n, verified=verified,
                                         sha256=p.stem, qualified=dict.fromkeys(names, good))))
        older(50, ["tools.carve"])
        older(67, ["tools.carve"])
        older(90, [])  # Losing the entry in an earlier patch must not make the warning disappear.
        older(98, ["markers.map_pair"], verified=False)
        older(110, [], verified=False)  # Do not let a new unverified port hide the player build.
        rc, out = self.check()
        self.assertEqual(rc, 0, out)
        warnings = [line for line in out.splitlines() if "warning: qualification" in line]
        self.assertEqual(len(warnings), 1, out)
        self.assertIn("server 100", warnings[0])
        self.assertIn("tools.carve", warnings[0])
        self.assertIn("67", warnings[0])
        self.assertNotIn("markers.map_pair", warnings[0])
        self.assertNotIn("qualified", json.loads(self.path.read_text()))
        self.edit(lambda r: r.update(qualified={"tools.carve": good}))
        self.assertNotIn("warning: qualification", self.check()[1])

    def test_lost_qualifications_tolerates_non_int_current_steam_build(self):
        good = {"level": "static", "date": "2026-12-15", "evidence": "measured"}
        verified = [
            (Path("a.json"), {"steam_build": None, "qualified": {}}),
            (Path("b.json"), {"steam_build": 50, "qualified": {"tools.carve": good}}),
        ]
        self.assertEqual(br.lost_qualifications(verified), {})
        all_none = [
            (Path("a.json"), {"steam_build": None, "qualified": {}}),
            (Path("b.json"), {"steam_build": None, "qualified": {"tools.carve": good}}),
        ]
        self.assertEqual(br.lost_qualifications(all_none), {})

    def test_qualify_adds_replaces_and_drops_entries(self):
        self.new("--verified", "--note", "ran things", "--hold", "feature:thing=why")
        pair = "c" * 64 + "/" + "d" * 64
        rc, out = self.qualify("tools.carve", "--level", "lab", "--date", "2026-11-11", "--evidence", "measured here")
        self.assertEqual(rc, 0, out)
        self.assertIn("qualify  tools.carve (lab)", out)
        rc, out = self.qualify("markers.map_pair", "--level", "static", "--date", "2026-12-03", "--evidence", "its client",
                               "--with", pair, "--with", "1" * 64 + "/" + "d" * 64)
        self.assertEqual(rc, 0, out)
        rec = json.loads(self.path.read_text())
        self.assertEqual(list(rec["qualified"]), ["markers.map_pair", "tools.carve"], "sorted by name")
        self.assertEqual(rec["qualified"]["tools.carve"], {"level": "lab", "date": "2026-11-11", "evidence": "measured here"})
        self.assertEqual(rec["qualified"]["markers.map_pair"]["with"], ["1" * 64 + "/" + "d" * 64, pair], "values sorted")
        keys = list(rec)
        self.assertEqual(keys.index("qualified"), keys.index("holds") + 1, "right after the holds (after the note without)")
        self.assertTrue(rec["verified"] and rec["note"] == "ran things", "nothing else changes")
        rc, out = self.qualify("tools.carve", "--level", "static", "--date", "2026-12-03", "--evidence", "re-read")
        self.assertEqual(rc, 0, out)
        self.assertIn("replace  tools.carve (static)", out)
        self.assertEqual(json.loads(self.path.read_text())["qualified"]["tools.carve"]["level"], "static")
        rc, out = self.qualify("--drop", "tools.carve", "--drop", "markers.map_pair")
        self.assertEqual(rc, 0, out)
        self.assertIn("drop     tools.carve", out)
        self.assertNotIn("qualified", json.loads(self.path.read_text()), "none left: no key (absent = none)")
        self.assertEqual(self.check()[0], 0)

    def test_without_holds_it_sits_after_the_note(self):
        self.new()
        self.assertEqual(self.qualify("tools.carve", "--level", "lab", "--evidence", "e")[0], 0)
        keys = list(json.loads(self.path.read_text()))
        self.assertEqual(keys.index("qualified"), keys.index("note") + 1)

    def test_refresh_and_apply_keep_them_and_a_plain_write_refuses(self):
        self.new()
        self.assertEqual(self.qualify("tools.carve", "--level", "lab", "--date", "2026-11-11", "--evidence", "e")[0], 0)
        rc, out = run(["server", str(self.exe), "--refresh"] + self.common)
        self.assertEqual(rc, 0, out)
        self.assertIn("1 qualified (tools.carve)", out)
        self.assertEqual(json.loads(self.path.read_text())["qualified"]["tools.carve"]["evidence"], "e")
        self.assertIn("has qualified entries", self.refused(["server", str(self.exe)] + self.common))
        rec = json.loads(self.path.read_text())
        self.assertEqual(self.apply(self.lab_result(rec, ["core"]))[0], 0)
        self.assertIn("tools.carve", json.loads(self.path.read_text())["qualified"])

    def test_bad_arguments_are_refused_and_nothing_is_written(self):
        self.new()
        q = ["qualify", "server", self.sha] + self.common
        ok = ["--level", "lab", "--evidence", "e"]
        self.assertIn("not asked for in Kiln's code", self.refused(q + ["test.only"] + ok))
        self.assertIn("not asked for in Kiln's code", self.refused(q + ["doc.only"] + ok))
        self.assertIn("not asked for in Kiln's code", self.refused(q + ["tools.carv"] + ok))
        self.assertIn("no qualification name", self.refused(q + ["tools/carve"] + ok))
        self.assertIn("--level", self.refused(q + ["tools.carve", "--level", "great", "--evidence", "e"]))
        self.assertIn("--evidence", self.refused(q + ["tools.carve", "--level", "lab"]))
        self.assertIn("--evidence", self.refused(q + ["tools.carve", "--level", "lab", "--evidence", " "]))
        self.assertIn("--date", self.refused(q + ["tools.carve"] + ok + ["--date", "12/03/2026"]))
        self.assertIn("not a value", self.refused(q + ["markers.map_pair"] + ok + ["--with", "a b"]))
        self.assertIn("twice", self.refused(q + ["markers.map_pair"] + ok + ["--with", "a/b", "--with", "a/b"]))
        self.assertIn("tools.carve is not qualified", self.refused(q + ["--drop", "tools.carve"]))
        self.assertIn("a name or --drop", self.refused(q))
        self.assertIn("no record", self.refused(["qualify", "server", "0" * 64] + self.common + ["tools.carve"] + ok))

    def test_check_refuses_malformed_entries(self):
        self.new()
        good = {"level": "lab", "date": "2026-12-03", "evidence": "e"}
        cases = [
            ([], "qualified is not an object"),
            ({"tools.carve": "lab"}, "qualified tools.carve: not an object"),
            ({"tools/carve": good}, "qualified tools/carve: no qualification name"),
            ({"tools.carv": good}, "qualified tools.carv: not asked for in Kiln's code"),
            ({"tools.carve": dict(good, level="great")}, "qualified tools.carve: level 'great'"),
            ({"tools.carve": dict(good, date="today")}, "qualified tools.carve: date 'today'"),
            ({"tools.carve": dict(good, evidence=" ")}, "qualified tools.carve: no evidence"),
            ({"tools.carve": dict(good, side="client")}, "qualified tools.carve: unknown key side"),
            ({"markers.map_pair": dict(good, **{"with": "a/b"})}, "qualified markers.map_pair: with is not a list of values"),
            ({"markers.map_pair": dict(good, **{"with": ["a b"]})}, "qualified markers.map_pair: with is not a list of values"),
            ({"markers.map_pair": dict(good, **{"with": []})}, "qualified markers.map_pair: an empty with"),
            ({"markers.map_pair": dict(good, **{"with": ["b/c", "a/b"]})}, "qualified markers.map_pair: with is not sorted"),
            ({"markers.map_pair": dict(good, **{"with": ["a/b", "a/b"]})}, "qualified markers.map_pair: with is not sorted"),
        ]
        for qualified, line in cases:
            with self.subTest(line=line):
                self.edit(lambda r: r.__setitem__("qualified", qualified))
                rc, out = self.check()
                self.assertEqual(rc, 1, out)
                self.assertIn(line, out)
        self.edit(lambda r: r.__setitem__("qualified", {"tools.carve": good}))
        rc, out = self.check()
        self.assertEqual(rc, 0, out)
        self.assertIn("1 qualified (tools.carve)", out)

    def test_check_refuses_a_name_given_twice(self):
        """json (here and in the core) keeps the last of a key given twice: the core qualifies neither, check says so."""
        self.new()
        text = self.path.read_text().rstrip().rstrip("}")
        entry = '{"level": "lab", "date": "2026-12-03", "evidence": "e"}'
        self.path.write_text(text + f', "qualified": {{"tools.carve": {entry}, "tools.carve": {entry}}}}}\n')
        rc, out = self.check()
        self.assertEqual(rc, 1, out)
        self.assertIn("qualified tools.carve: given twice", out)
        self.path.write_text(text + f', "qualified": {{"tools.carve": {entry}}}, "qualified": {{"tools.carve": {entry}}}}}\n')
        rc, out = self.check()
        self.assertEqual(rc, 1, out)
        self.assertIn("qualified is given twice", out)
        # a name that is also a key elsewhere (another section, an entry's own key) is no duplicate
        self.path.write_text(text + f', "qualified": {{"tools.carve": {entry}}}}}\n')
        self.assertEqual(self.check()[0], 0)

    def test_check_validates_superseded_records_too(self):
        """The core reads the "qualified" of whichever record matches the running exe, also an older build's."""
        self.new()
        old = self.builds / "server" / ("0" * 64 + ".json")
        old.write_text(json.dumps({"sha256": "0" * 64, "steam_build": 5, "verified": True, "note": "",
                                   "qualified": {"tools.carv": {"level": "lab", "date": "2026-12-03", "evidence": "e"}},
                                   "features": {}, "symbols": {}, "constants": {}}))
        rc, out = self.check()
        self.assertEqual(rc, 1, out)
        self.assertIn("qualified tools.carv: not asked for in Kiln's code", out)


class Collect(unittest.TestCase):
    def test_a_boot_folder_becomes_a_result(self):
        with tempfile.TemporaryDirectory() as tmp:
            k = Path(tmp) / "srv" / "kiln"
            (k / "logs").mkdir(parents=True)
            (k / "kiln.json").write_text('{"policy": "any"}')
            (k / "logs" / "sigdb-report.json").write_text(json.dumps({
                "kiln": "0.0.0-test", "exe_sha256": "ab" * 32,
                "symbols": {"S": {"ok": True, "rva": "0x10"}, "@S.fields": {"ok": True}, "T": {"ok": False}},
                "constants": {"c": {"ok": True, "value": "0x8"}}, "features": {"f": True}}))
            earlier = Path(tmp) / "boot1.log"
            earlier.write_text("[I 1] [mod:w-test] w-test: PASS one\n[I 2] [mod:w-test] READY stop\n")
            (k / "logs" / "kiln.log").write_text(
                "[I 0] [kiln] side: server (pdb enshrouded_server.pdb)\n"
                "[I 0] [kiln] service kiln.w v1 published by service:kiln-w.dll\n"
                "[I 0] [kiln] boot complete; handing control to the game\n"
                "[I 1] [mod:w-test] w-test: PASS two\n"
                "[I 1] [mod:w-test] w-test: done, 2 passed, 0 failed\n"
                "[I 1] [mod:x-test] x-test: PASS a\n"
                "[I 1] [mod:x-test] x-test: FAIL b: wrong\n"
                "[I 1] [mod:x-test] summary: 1 PASS, 1 FAIL\n")
            r = br.collect(k.parent, "w", {"w": ["w-test"], "core": ["x-test"], "gone": ["y-test"]}, "mylab",
                           earlier_logs=[earlier])
        self.assertEqual(r["values"]["symbols"], {"S": "0x10", "@S.fields": True, "T": False})
        self.assertTrue(r["boot_complete"])
        self.assertEqual(r["boots"], 2)
        w = r["services"]["w"]
        self.assertTrue(w["loaded"])
        self.assertEqual((w["tests"]["w-test"]["passed"], w["tests"]["w-test"]["failed"]), (2, 0))
        self.assertTrue(w["tests"]["w-test"]["finished"])
        x = r["services"]["core"]["tests"]["x-test"]
        self.assertEqual((x["passed"], x["failed"], x["fails"]), (1, 1, ["x-test: FAIL b: wrong"]))
        self.assertFalse(r["services"]["gone"]["loaded"])
        self.assertFalse(r["services"]["gone"]["tests"]["y-test"]["finished"])


class VfxCatalog(Fixture):
    def test_only_explicit_builds_in_the_header_qualify(self):
        with tempfile.TemporaryDirectory() as d:
            catalog = Path(d) / "game-vfx-params.tsv"
            self.assertTrue(br.vfx_catalog_problem(100, catalog))
            catalog.write_text("# client 1200, svn=100,200; generated\nrow svn=300\n", encoding="utf-8")
            for build in (100, 200):
                self.assertIsNone(br.vfx_catalog_problem(build, catalog))
            for build in (10, 1200, 300, None, 0, "100"):
                self.assertTrue(br.vfx_catalog_problem(build, catalog))
            catalog.write_text("# no data build\n", encoding="utf-8")
            self.assertTrue(br.vfx_catalog_problem(100, catalog))
            for header in ("row svn=100", "# svn=100x", "# svn=100,200oops", "# svn=100,", "# svn=100.1"):
                with self.subTest(header=header):
                    catalog.write_text(header + "\n", encoding="utf-8")
                    self.assertTrue(br.vfx_catalog_problem(100, catalog))
            catalog.write_text("# svn=2147483648;\n", encoding="utf-8")
            self.assertTrue(br.vfx_catalog_problem(2147483648, catalog))
            catalog.write_text("\n# svn=100,200;\n", encoding="utf-8-sig")
            self.assertIsNone(br.vfx_catalog_problem(100, catalog))

    def test_verified_build_with_missing_catalog_fails_without_a_record_refresh_hint(self):
        self.new_record("--verified", "--svn", "200")
        with patch.object(br, "BUILDS", self.builds), patch.object(br, "vfx_catalog_problem", return_value="missing VFX"):
            rc, lines = self.check()
        self.assertNotEqual(rc, 0)
        self.assertIn("missing VFX", lines)
        self.assertNotIn("--refresh", lines)
        self.assertNotIn("ok   server", lines)

    def test_unverified_record_does_not_hide_newest_verified_build(self):
        future = self.new_record("--verified", "--svn", "200")
        future.update(verified=False, svn=201, steam_build=101)
        self.path.with_name("future.json").write_text(json.dumps(future))
        self.assertEqual(self.check()[0], 0)  # external build directory
        with patch.object(br, "BUILDS", self.builds), patch.object(br, "vfx_catalog_problem", return_value="missing VFX") as gate:
            rc, lines = self.check()
        self.assertNotEqual(rc, 0)
        gate.assert_called_once_with(200, br.REPO / "managed/services/Kiln.Vfx/Data/game-vfx-params.tsv")
        self.assertIn("missing VFX", lines)

    def test_missing_parser_is_not_a_record_refresh_problem(self):
        self.new_record("--verified", "--svn", "200")
        with patch.object(br, "BUILDS", self.builds), patch.object(br, "vfx_catalog_problem", return_value=None), \
                patch.object(br, "production_allowlist_problems", return_value=["missing parser format"]):
            rc, lines = self.check()
        self.assertNotEqual(rc, 0)
        self.assertIn("missing parser format", lines)
        self.assertNotIn("--refresh", lines)

    def test_unverified_port_cannot_hide_a_missing_production_allowlist_entry(self):
        verified = self.new_record("--verified", "--svn", "200")
        self.path.with_name("future.json").write_text(json.dumps(
            dict(verified, verified=False, svn=201, steam_build=101)))
        with patch.object(br, "production_allowlist_problems", return_value=["missing parser format"]) as gate:
            self.assertEqual(self.check()[0], 0)
            gate.assert_not_called()
            with patch.object(br, "BUILDS", self.builds), patch.object(br, "vfx_catalog_problem", return_value=None):
                rc, lines = self.check()
        self.assertNotEqual(rc, 0)
        self.assertIn("missing parser format", lines)
        self.assertNotIn("--refresh", lines)
        gate.assert_called_once()
        self.assertEqual(gate.call_args.args[:2], ("server", verified))


class ProductionAllowlists(unittest.TestCase):
    SHA_A = "a" * 64
    SHA_B = "b" * 64
    SHA_C = "c" * 64

    def setUp(self):
        formats = patch.dict(br.SERVER_CHARACTER_RESULTS, {100: "HasEntity", 99: "IsNew"})
        formats.start()
        self.addCleanup(formats.stop)

    def test_verified_server_requires_the_measured_result_not_just_a_known_hash(self):
        wire = br.REPO / "native/services/characters/server_wire.h"
        defs = br.SYMBOLS / "server.d/server-characters.json"
        builds = json.loads(defs.read_text())["features"]["characters.server"]["qualification"]["builds"]
        current = max(builds, key=lambda row: row["steam_build"])
        with tempfile.TemporaryDirectory() as d:
            draft = Path(d) / "server_wire.h"
            draft.write_text(wire.read_text().replace("return UploadResult::HasEntity;", "return UploadResult::IsNew;"))
            issue = br.server_character_upload_result_problem(current["exe_sha256"], current["steam_build"], draft, defs)
            self.assertIsNotNone(issue)
            self.assertIn("HasEntity", issue)
            self.assertIn("IsNew", issue)

    def test_server_character_upload_result_catches_stale_and_unclosed_allowlists(self):
        with tempfile.TemporaryDirectory() as d:
            wire = Path(d) / "server_wire.h"
            defs = Path(d) / "server-characters.json"
            self.assertTrue(br.server_character_upload_result_problem(self.SHA_A, 100, wire, defs))
            wire.write_text(
                f'constexpr UploadResult upload_result(std::string_view sha) {{\n'
                f'    if (sha == "{self.SHA_A}")\n'
                f'        return UploadResult::HasEntity;\n'
                f'    if (sha == "{self.SHA_B}")\n'
                f'        return UploadResult::IsNew;\n'
                f'    return UploadResult::Unknown;\n'
                f'}}\n',
                encoding="utf-8",
            )
            defs.write_text(json.dumps({
                "features": {"characters.server": {"qualification": {"builds": [
                    {"steam_build": 100, "exe_sha256": self.SHA_A},
                    {"steam_build": 99, "exe_sha256": self.SHA_B},
                ]}}}
            }), encoding="utf-8")
            self.assertIsNone(br.server_character_upload_result_problem(self.SHA_A, 100, wire, defs))
            self.assertTrue(br.server_character_upload_result_problem(self.SHA_C, 101, wire, defs))
            with patch.dict(br.SERVER_CHARACTER_RESULTS, {100: "HasEntity"}, clear=True):
                self.assertIn("no measured parser result",
                              br.server_character_upload_result_problem(self.SHA_A, 100, wire, defs))
            # Even without defs_path (or before server-characters.json lists the build), require_sha must verify
            # the running server's measured parser result instead of accepting any known-SHA branch.
            with patch.dict(br.SERVER_CHARACTER_RESULTS, {100: "IsNew"}):
                mismatch = br.server_character_upload_result_problem(self.SHA_A, 100, wire, defs_path=None)
                self.assertIsNotNone(mismatch)
                self.assertIn("HasEntity", mismatch)
                self.assertIn("IsNew", mismatch)
            with patch.dict(br.SERVER_CHARACTER_RESULTS, {}, clear=True):
                unmeasured = br.server_character_upload_result_problem(self.SHA_A, 100, wire, defs_path=None)
                self.assertIsNotNone(unmeasured)
                self.assertIn("no measured parser result", unmeasured)
            # Qualified in sigdb but missing from server_wire.h (the 27410843 dev.33.6 failure mode).
            defs.write_text(json.dumps({
                "features": {"characters.server": {"qualification": {"builds": [
                    {"steam_build": 100, "exe_sha256": self.SHA_A},
                    {"steam_build": 101, "exe_sha256": self.SHA_C},
                ]}}}
            }), encoding="utf-8")
            self.assertTrue(br.server_character_upload_result_problem(self.SHA_A, 100, wire, defs))
            # Missing Unknown refusal fails closed.
            wire.write_text(
                f'constexpr UploadResult upload_result(std::string_view sha) {{\n'
                f'    if (sha == "{self.SHA_A}") return UploadResult::HasEntity;\n'
                f'    return UploadResult::HasEntity;\n'
                f'}}\n',
                encoding="utf-8",
            )
            self.assertTrue(br.server_character_upload_result_problem(self.SHA_A, 100, wire))
            # Duplicate SHA across branches is refused.
            wire.write_text(
                f'constexpr UploadResult upload_result(std::string_view sha) {{\n'
                f'    if (sha == "{self.SHA_A}") return UploadResult::HasEntity;\n'
                f'    if (sha == "{self.SHA_A}") return UploadResult::IsNew;\n'
                f'    return UploadResult::Unknown;\n'
                f'}}\n',
                encoding="utf-8",
            )
            self.assertTrue(br.server_character_upload_result_problem(self.SHA_A, 100, wire))
            # Unmatched if-clauses with calls (containing ')') or early returns must not bypass the check.
            wire.write_text(
                f'constexpr UploadResult upload_result(std::string_view sha) {{\n'
                f'    if (sha.size() == 64) return UploadResult::HasEntity;\n'
                f'    if (sha == "{self.SHA_A}") return UploadResult::HasEntity;\n'
                f'    return UploadResult::Unknown;\n'
                f'}}\n',
                encoding="utf-8",
            )
            self.assertTrue(br.server_character_upload_result_problem(self.SHA_A, 100, wire))
            wire.write_text(
                f'constexpr UploadResult upload_result(std::string_view sha) {{\n'
                f'    return UploadResult::HasEntity;\n'
                f'    if (sha == "{self.SHA_A}") return UploadResult::HasEntity;\n'
                f'    return UploadResult::Unknown;\n'
                f'}}\n',
                encoding="utf-8",
            )
            self.assertTrue(br.server_character_upload_result_problem(self.SHA_A, 100, wire))
            # Block comments inside the classifier are stripped cleanly.
            wire.write_text(
                f'constexpr UploadResult upload_result(std::string_view sha) {{\n'
                f'    /* verified on build 100 */\n'
                f'    if (sha == "{self.SHA_A}") return UploadResult::HasEntity;\n'
                f'    return UploadResult::Unknown;\n'
                f'}}\n',
                encoding="utf-8",
            )
            self.assertIsNone(br.server_character_upload_result_problem(self.SHA_A, 100, wire))

    def test_placement_origins_catches_stale_and_non_exact_allowlists(self):
        with tempfile.TemporaryDirectory() as d:
            src = Path(d) / "placement_origins.cpp"
            self.assertTrue(br.placement_origins_profile_problem("server", 100, src))
            src.write_text(
                'bool profile_has_origins() {\n'
                '    return engine->identity(&image) == KILN_OK && image.status == KILN_ENGINE_EXACT &&\n'
                '        (std::strncmp(image.profile_id, "enshrouded-server-100", sizeof image.profile_id) == 0 ||\n'
                '         std::strncmp(image.profile_id, "enshrouded-client-200", sizeof image.profile_id) == 0);\n'
                '}\n',
                encoding="utf-8",
            )
            self.assertIsNone(br.placement_origins_profile_problem("server", 100, src))
            self.assertIsNone(br.placement_origins_profile_problem("client", 200, src))
            self.assertTrue(br.placement_origins_profile_problem("server", 101, src))
            self.assertTrue(br.placement_origins_profile_problem("client", 201, src))
            self.assertTrue(br.placement_origins_profile_problem("client", 100, src))
            # Dropping KILN_ENGINE_EXACT is refused.
            src.write_text(
                'bool profile_has_origins() {\n'
                '    return engine->identity(&image) == KILN_OK &&\n'
                '        (std::strncmp(image.profile_id, "enshrouded-server-100", sizeof image.profile_id) == 0);\n'
                '}\n',
                encoding="utf-8",
            )
            self.assertTrue(br.placement_origins_profile_problem("server", 100, src))
            # Early return true, short-circuit bypass, and duplicate entries are refused.
            src.write_text(
                'bool profile_has_origins() {\n'
                '    return true;\n'
                '    return engine->identity(&image) == KILN_OK && image.status == KILN_ENGINE_EXACT &&\n'
                '        (std::strncmp(image.profile_id, "enshrouded-server-100", sizeof image.profile_id) == 0);\n'
                '}\n',
                encoding="utf-8",
            )
            self.assertTrue(br.placement_origins_profile_problem("server", 100, src))
            src.write_text(
                'bool profile_has_origins() {\n'
                '    return true || engine->identity(&image) == KILN_OK && image.status == KILN_ENGINE_EXACT &&\n'
                '        (std::strncmp(image.profile_id, "enshrouded-server-100", sizeof image.profile_id) == 0);\n'
                '}\n',
                encoding="utf-8",
            )
            self.assertTrue(br.placement_origins_profile_problem("server", 100, src))
            src.write_text(
                'bool profile_has_origins() {\n'
                '    return engine->identity(&image) == KILN_OK && image.status == KILN_ENGINE_EXACT &&\n'
                '        (std::strncmp(image.profile_id, "enshrouded-server-100", sizeof image.profile_id) == 0 ||\n'
                '         std::strncmp(image.profile_id, "enshrouded-server-100", sizeof image.profile_id) == 0);\n'
                '}\n',
                encoding="utf-8",
            )
            self.assertTrue(br.placement_origins_profile_problem("server", 100, src))

    def test_owned_entity_profiles_catches_stale_and_prefix_allowlists(self):
        with tempfile.TemporaryDirectory() as d:
            src = Path(d) / "OwnedEntityRuntime.cs"
            self.assertTrue(br.owned_entity_profile_problem("server", 100, src))
            src.write_text(
                '    internal static OwnedSpawnQualification QualificationForProfile(ReadOnlySpan<byte> profile, bool incarnations = false) =>\n'
                '        (profile.StartsWith("enshrouded-server-100\\0"u8))\n'
                '            ? OwnedSpawnQualification.Transient | (incarnations ? OwnedSpawnQualification.Incarnation : OwnedSpawnQualification.None)\n'
                '            : OwnedSpawnQualification.None;\n',
                encoding="utf-8",
            )
            self.assertIsNone(br.owned_entity_profile_problem("server", 100, src))
            self.assertTrue(br.owned_entity_profile_problem("server", 101, src))
            # Missing NUL terminator or None fallback is refused.
            src.write_text(
                '    internal static OwnedSpawnQualification QualificationForProfile(ReadOnlySpan<byte> profile, bool incarnations = false) =>\n'
                '        (profile.StartsWith("enshrouded-server-100"u8))\n'
                '            ? OwnedSpawnQualification.Transient\n'
                '            : OwnedSpawnQualification.None;\n',
                encoding="utf-8",
            )
            self.assertTrue(br.owned_entity_profile_problem("server", 100, src))
            # Hosted profiles are distinct even if a server has the same build number.
            src.write_text(
                '    internal static OwnedSpawnQualification QualificationForProfile(ReadOnlySpan<byte> profile, bool incarnations = false) =>\n'
                '        (profile.StartsWith("enshrouded-server-100\\0"u8) ||\n'
                '         profile.StartsWith("enshrouded-client-200\\0"u8))\n'
                '            ? OwnedSpawnQualification.Transient\n'
                '            : OwnedSpawnQualification.None;\n',
                encoding="utf-8",
            )
            self.assertIsNone(br.owned_entity_profile_problem("server", 100, src))
            self.assertIsNone(br.owned_entity_profile_problem("client", 200, src))
            self.assertTrue(br.owned_entity_profile_problem("client", 100, src))
            self.assertTrue(br.owned_entity_profile_problem("server", 200, src))
            valid = src.read_text(encoding="utf-8")
            src.write_text(valid.replace("=>", "=> // one list; both sides"), encoding="utf-8")
            self.assertIsNone(br.owned_entity_profile_problem("client", 200, src))
            for bad in ["enshrouded-client-200", "enshrouded-client-200-more\\0", "enshrouded-other-200\\0"]:
                src.write_text(valid.replace("enshrouded-client-200\\0", bad), encoding="utf-8")
                self.assertTrue(br.owned_entity_profile_problem("server", 100, src))
            # Unanchored short-circuits and duplicates are refused.
            src.write_text(
                '    internal static OwnedSpawnQualification QualificationForProfile(ReadOnlySpan<byte> profile, bool incarnations = false) =>\n'
                '        true || (profile.StartsWith("enshrouded-server-100\\0"u8))\n'
                '            ? OwnedSpawnQualification.Transient\n'
                '            : OwnedSpawnQualification.None;\n',
                encoding="utf-8",
            )
            self.assertTrue(br.owned_entity_profile_problem("server", 100, src))
            src.write_text(
                '    internal static OwnedSpawnQualification QualificationForProfile(ReadOnlySpan<byte> profile, bool incarnations = false) =>\n'
                '        (profile.StartsWith("enshrouded-server-100\\0"u8) ||\n'
                '         profile.StartsWith("enshrouded-server-100\\0"u8))\n'
                '            ? OwnedSpawnQualification.Transient\n'
                '            : OwnedSpawnQualification.None;\n',
                encoding="utf-8",
            )
            self.assertTrue(br.owned_entity_profile_problem("server", 100, src))

    def test_production_allowlist_problems_coordinates_record_and_holds(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            (root / "native/services/characters").mkdir(parents=True)
            (root / "native/services/world").mkdir(parents=True)
            (root / "managed/services/Kiln.Saves").mkdir(parents=True)
            (root / "sigdb/engine/server").mkdir(parents=True)
            (root / "sigdb/engine/client").mkdir(parents=True)
            (root / "sigdb/symbols/server.d").mkdir(parents=True)
            (root / "sigdb/engine/server/100.json").write_text("{}", encoding="utf-8")
            (root / "sigdb/engine/client/200.json").write_text("{}", encoding="utf-8")
            (root / "sigdb/symbols/server.d/server-characters.json").write_text(json.dumps({
                "features": {"characters.server": {"qualification": {"builds": [
                    {"steam_build": 100, "exe_sha256": self.SHA_A},
                ]}}}
            }), encoding="utf-8")
            (root / "sigdb/symbols/server.d/entity-lifetime.json").write_text(json.dumps({
                "features": {"world.entity_incarnation": {"qualification": {"builds": [
                    {"steam_build": 100, "exe_sha256": self.SHA_A},
                ]}}}
            }), encoding="utf-8")
            (root / "native/services/characters/server_wire.h").write_text(
                f'constexpr UploadResult upload_result(std::string_view sha) {{\n'
                f'    if (sha == "{self.SHA_A}") return UploadResult::HasEntity;\n'
                f'    return UploadResult::Unknown;\n'
                f'}}\n',
                encoding="utf-8",
            )
            (root / "native/services/world/placement_origins.cpp").write_text(
                'bool profile_has_origins() {\n'
                '    return engine->identity(&image) == KILN_OK && image.status == KILN_ENGINE_EXACT &&\n'
                '        (std::strncmp(image.profile_id, "enshrouded-server-100", sizeof image.profile_id) == 0 ||\n'
                '         std::strncmp(image.profile_id, "enshrouded-client-200", sizeof image.profile_id) == 0);\n'
                '}\n',
                encoding="utf-8",
            )
            (root / "managed/services/Kiln.Saves/OwnedEntityRuntime.cs").write_text(
                '    internal static OwnedSpawnQualification QualificationForProfile(ReadOnlySpan<byte> profile, bool incarnations = false) =>\n'
                '        (profile.StartsWith("enshrouded-server-100\\0"u8))\n'
                '            ? OwnedSpawnQualification.Transient\n'
                '            : OwnedSpawnQualification.None;\n',
                encoding="utf-8",
            )
            srv = {"verified": True, "steam_build": 100, "sha256": self.SHA_A, "features": {"characters.server": True}}
            cli = {"verified": True, "steam_build": 200, "sha256": self.SHA_B, "qualified": {"world.entity_incarnation": {"level": "static"}}}
            self.assertEqual([], br.production_allowlist_problems("server", srv, root / "sigdb/symbols", root))
            # A lifetime-qualified hosted build needs both placement and owned transient spawn coverage.
            problems = br.production_allowlist_problems("client", cli, root / "sigdb/symbols", root)
            self.assertEqual(1, len(problems), problems)
            self.assertIn("does not list enshrouded-client-200", problems[0])
            owned = root / "managed/services/Kiln.Saves/OwnedEntityRuntime.cs"
            owned.write_text(owned.read_text(encoding="utf-8").replace(
                'u8))', 'u8) || profile.StartsWith("enshrouded-client-200\\0"u8))'), encoding="utf-8")
            self.assertEqual([], br.production_allowlist_problems("client", cli, root / "sigdb/symbols", root))
            # A future build with engine profile + lifetime qualification but stale allowlists fails all three on server.
            (root / "sigdb/engine/server/101.json").write_text("{}", encoding="utf-8")
            (root / "sigdb/symbols/server.d/entity-lifetime.json").write_text(json.dumps({
                "features": {"world.entity_incarnation": {"qualification": {"builds": [
                    {"steam_build": 101, "exe_sha256": self.SHA_C},
                ]}}}
            }), encoding="utf-8")
            srv_new = {"verified": True, "steam_build": 101, "sha256": self.SHA_C, "features": {"characters.server": True}}
            probs = br.production_allowlist_problems("server", srv_new, root / "sigdb/symbols", root)
            self.assertEqual(3, len(probs), probs)
            # Holding characters.server and world.entity_incarnation suppresses requirements for that held build.
            srv_held = {**srv_new, "holds": [
                {"feature": "characters.server", "reason": "pending"},
                {"feature": "world.entity_incarnation", "reason": "pending"},
            ]}
            self.assertEqual([], br.production_allowlist_problems("server", srv_held, root / "sigdb/symbols", root))
            # Unresolved world.entity_incarnation cannot qualify lifetime even if a stale qualified entry exists.
            cli_unresolved = {**cli, "steam_build": 201, "features": {"world.entity_incarnation": False}}
            (root / "sigdb/engine/client/201.json").write_text("{}", encoding="utf-8")
            self.assertEqual([], br.production_allowlist_problems("client", cli_unresolved, root / "sigdb/symbols", root))
            # Structural checks still reject unterminated client entries even when the newest build holds lifetime.
            (root / "managed/services/Kiln.Saves/OwnedEntityRuntime.cs").write_text(
                '    internal static OwnedSpawnQualification QualificationForProfile(ReadOnlySpan<byte> profile, bool incarnations = false) =>\n'
                '        (profile.StartsWith("enshrouded-server-100\\0"u8) ||\n'
                '         profile.StartsWith("enshrouded-client-200"u8))\n'
                '            ? OwnedSpawnQualification.Transient\n'
                '            : OwnedSpawnQualification.None;\n',
                encoding="utf-8",
            )
            held_probs = br.production_allowlist_problems("server", srv_held, root / "sigdb/symbols", root)
            self.assertEqual(1, len(held_probs), held_probs)
            self.assertIn("NUL-terminated", held_probs[0])

    def test_check_coordinates_vfx_gate_and_production_allowlists(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            for rel in (
                "sigdb/builds/server", "sigdb/builds/client",
                "sigdb/symbols/server.d", "sigdb/symbols/client.d",
                "sigdb/engine/server", "sigdb/engine/client",
                "managed/services/Kiln.Vfx/Data",
                "managed/services/Kiln.Saves",
                "native/services/characters",
                "native/services/world",
            ):
                (root / rel).mkdir(parents=True)
            empty_defs = json.dumps({"format": 1, "symbols": {}, "constants": {}, "features": {}})
            (root / "sigdb/symbols/server.json").write_text(empty_defs, encoding="utf-8")
            (root / "sigdb/symbols/client.json").write_text(empty_defs, encoding="utf-8")
            (root / "sigdb/symbols/server.d/server-characters.json").write_text(json.dumps({
                "format": 1, "side": "server", "symbols": {}, "constants": {},
                "features": {"characters.server": {"symbols": [], "constants": [], "qualification": {"builds": [
                    {"steam_build": 100, "exe_sha256": self.SHA_A},
                ]}}},
            }), encoding="utf-8")
            (root / "sigdb/symbols/server.d/entity-lifetime.json").write_text(json.dumps({
                "format": 1, "side": "server", "symbols": {}, "constants": {},
                "features": {"world.entity_incarnation": {"symbols": [], "constants": [], "qualification": {"builds": [
                    {"steam_build": 100, "exe_sha256": self.SHA_A},
                ]}}},
            }), encoding="utf-8")
            (root / "sigdb/symbols/client.d/server-characters.json").write_text(json.dumps({
                "format": 1, "side": "client", "symbols": {}, "constants": {}, "features": {},
            }), encoding="utf-8")
            (root / "sigdb/engine/server/100.json").write_text("{}", encoding="utf-8")
            (root / "sigdb/engine/client/200.json").write_text("{}", encoding="utf-8")
            (root / "managed/services/Kiln.Vfx/Data/game-vfx-params.tsv").write_text(
                "# client 200, svn=500; generated\n", encoding="utf-8",
            )
            (root / "native/services/characters/server_wire.h").write_text(
                f'constexpr UploadResult upload_result(std::string_view sha) {{\n'
                f'    if (sha == "{self.SHA_A}") return UploadResult::HasEntity;\n'
                f'    return UploadResult::Unknown;\n'
                f'}}\n',
                encoding="utf-8",
            )
            (root / "native/services/world/placement_origins.cpp").write_text(
                'bool profile_has_origins() {\n'
                '    return engine->identity(&image) == KILN_OK && image.status == KILN_ENGINE_EXACT &&\n'
                '        (std::strncmp(image.profile_id, "enshrouded-server-100", sizeof image.profile_id) == 0 ||\n'
                '         std::strncmp(image.profile_id, "enshrouded-client-200", sizeof image.profile_id) == 0);\n'
                '}\n',
                encoding="utf-8",
            )
            (root / "managed/services/Kiln.Saves/OwnedEntityRuntime.cs").write_text(
                '    internal static OwnedSpawnQualification QualificationForProfile(ReadOnlySpan<byte> profile, bool incarnations = false) =>\n'
                '        (profile.StartsWith("enshrouded-server-100\\0"u8) ||\n'
                '         profile.StartsWith("enshrouded-client-200\\0"u8))\n'
                '            ? OwnedSpawnQualification.Transient\n'
                '            : OwnedSpawnQualification.None;\n',
                encoding="utf-8",
            )
            must_file = root / "must_port.json"
            must_file.write_text('{"format": 1, "names": []}\n', encoding="utf-8")
            caps_dir = root / "caps"
            caps_dir.mkdir()
            (caps_dir / "lifetime.cpp").write_text('const char* q = "qualified/world.entity_incarnation";\n', encoding="utf-8")

            def write_records(srv_build=100, srv_sha=self.SHA_A, cli_build=200, cli_sha=self.SHA_B,
                              svn=500, verified=True, srv_holds=None):
                for p in (root / "sigdb/builds/server").glob("*.json"):
                    p.unlink()
                for p in (root / "sigdb/builds/client").glob("*.json"):
                    p.unlink()
                srv_rec = {
                    "sha256": srv_sha, "side": "server", "record": br.RECORD,
                    "steam_build": srv_build, "svn": svn, "verified": verified, "note": "test",
                    "features": {"characters.server": True, "world.entity_incarnation": True},
                    "symbols": {}, "constants": {},
                    "services": {
                        "server-characters": {"level": "static", "date": "2026-12-15", "evidence": "test",
                                              "symbols": {}, "constants": {}, "features": {"characters.server": "static"}},
                        "entity-lifetime": {"level": "static", "date": "2026-12-15", "evidence": "test",
                                            "symbols": {}, "constants": {}, "features": {"world.entity_incarnation": "static"}},
                    },
                }
                if srv_holds:
                    srv_rec["holds"] = srv_holds
                cli_rec = {
                    "sha256": cli_sha, "side": "client", "record": br.RECORD,
                    "steam_build": cli_build, "svn": svn, "verified": verified, "note": "test",
                    "qualified": {"world.entity_incarnation": {"level": "static", "date": "2026-12-15", "evidence": "test"}},
                    "features": {"world.entity_incarnation": True},
                    "symbols": {}, "constants": {},
                    "services": {
                        "entity-lifetime": {"level": "static", "date": "2026-12-15", "evidence": "test",
                                            "symbols": {}, "constants": {}, "features": {"world.entity_incarnation": "static"}},
                    },
                }
                (root / f"sigdb/builds/server/{srv_sha}.json").write_text(json.dumps(srv_rec), encoding="utf-8")
                (root / f"sigdb/builds/client/{cli_sha}.json").write_text(json.dumps(cli_rec), encoding="utf-8")

            def run_check():
                with patch.object(br, "REPO", root), patch.object(br, "BUILDS", root / "sigdb/builds"):
                    return br.check(
                        sides=("server", "client"),
                        symbols_dir=root / "sigdb/symbols",
                        builds_dir=root / "sigdb/builds",
                        must_port_list=must_file,
                        capability_roots=(caps_dir,),
                    )

            write_records()
            ok, lines = run_check()
            self.assertTrue(ok, "\n".join(lines))

            # Stale VFX catalog only: fails cleanly without suggesting --refresh.
            write_records(svn=501)
            ok, lines = run_check()
            text = "\n".join(lines)
            self.assertFalse(ok, text)
            self.assertIn("game VFX parameter catalog", text)
            self.assertNotIn("upload_result allowlist", text)
            self.assertNotIn("--refresh", text)

            # Both stale VFX catalog and stale production allowlists report together (neither masks the other).
            (root / "sigdb/engine/server/101.json").write_text("{}", encoding="utf-8")
            (root / "sigdb/engine/client/201.json").write_text("{}", encoding="utf-8")
            (root / "sigdb/symbols/server.d/entity-lifetime.json").write_text(json.dumps({
                "format": 1, "side": "server", "symbols": {}, "constants": {},
                "features": {"world.entity_incarnation": {"symbols": [], "constants": [], "qualification": {"builds": [
                    {"steam_build": 101, "exe_sha256": self.SHA_C},
                ]}}},
            }), encoding="utf-8")
            write_records(srv_build=101, srv_sha=self.SHA_C, cli_build=201, cli_sha="d" * 64, svn=501)
            ok, lines = run_check()
            text = "\n".join(lines)
            self.assertFalse(ok, text)
            self.assertIn("game VFX parameter catalog", text)
            self.assertIn("upload_result allowlist", text)
            self.assertIn("placement origins profile allowlist", text)
            self.assertIn("owned entity transient-spawn profile allowlist", text)
            self.assertNotIn("--refresh", text)

            # Holds on characters.server + world.entity_incarnation suppress new-build allowlist errors,
            # while VFX catalog gate still enforces svn=501.
            write_records(
                srv_build=101, srv_sha=self.SHA_C, cli_build=200, cli_sha=self.SHA_B, svn=501,
                srv_holds=[
                    {"feature": "characters.server", "reason": "pending"},
                    {"feature": "world.entity_incarnation", "reason": "pending"},
                ],
            )
            ok, lines = run_check()
            text = "\n".join(lines)
            self.assertFalse(ok, text)
            self.assertIn("game VFX parameter catalog", text)
            self.assertNotIn("upload_result allowlist", text)
            self.assertNotIn("owned entity transient-spawn profile allowlist", text)

            # Unverified newest record skips both VFX catalog and production allowlist checks.
            write_records(srv_build=101, srv_sha=self.SHA_C, cli_build=201, cli_sha="d" * 64, svn=501, verified=False)
            ok, lines = run_check()
            self.assertTrue(ok, "\n".join(lines))


class AskedQualifications(unittest.TestCase):
    """Every "qualified/<name>" asked in non-test native/ code must be qualified on the newest verified build."""

    SHA = "a" * 64

    def _tree(self, root, *, client_features=None, server_features=None, native_files=None):
        for rel in ("sigdb/symbols/client.d", "sigdb/symbols/server.d", "native/services/visuals"):
            (root / rel).mkdir(parents=True, exist_ok=True)
        (root / "sigdb/symbols/client.json").write_text(json.dumps({
            "format": 1, "symbols": {}, "constants": {}, "features": client_features or {},
        }), encoding="utf-8")
        (root / "sigdb/symbols/server.json").write_text(json.dumps({
            "format": 1, "symbols": {}, "constants": {}, "features": server_features or {},
        }), encoding="utf-8")
        for rel, text in (native_files or {}).items():
            p = root / rel
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(text, encoding="utf-8")

    def test_unqualified_asked_feature_fails_and_inline_or_record_qualifies_it(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            self._tree(
                root,
                client_features={
                    "visuals.body_places": {"symbols": [], "constants": ["body/render.instances"]},
                },
                native_files={
                    "native/services/visuals/body_places.cpp": 'bool ok = api->feature("qualified/visuals.body_places");\n',
                    "native/services/visuals/tests/ignore_test.cpp": 'api->feature("qualified/visuals.never");\n',
                },
            )
            rec = {
                "verified": True, "steam_build": 27410447, "sha256": self.SHA,
                "features": {"visuals.body_places": True},
                "constants": {"body/render.instances": "0xa0"},
            }
            probs = br.asked_qualification_problems("client", rec, root / "sigdb/symbols", root)
            self.assertEqual(len(probs), 1, probs)
            self.assertIn("visuals.body_places", probs[0])
            self.assertIn("body_places.cpp", probs[0])
            # Record qualification clears it.
            rec_q = {**rec, "qualified": {"visuals.body_places": {"level": "static", "date": "2026-12-25", "evidence": "ok"}}}
            self.assertEqual([], br.asked_qualification_problems("client", rec_q, root / "sigdb/symbols", root))
            # A hold also suppresses it.
            rec_h = {**rec, "holds": [{"feature": "visuals.body_places", "reason": "held"}]}
            self.assertEqual([], br.asked_qualification_problems("client", rec_h, root / "sigdb/symbols", root))
            # Inline qualification with matching SHA and constant clears it; mismatched constant fails.
            self._tree(
                root,
                client_features={
                    "visuals.body_places": {
                        "symbols": [], "constants": ["body/render.instances"],
                        "qualification": {"side": "client", "level": "static", "builds": [
                            {"exe_sha256": self.SHA, "steam_build": 27410447, "constants": {"body/render.instances": 160}},
                        ]},
                    },
                },
            )
            self.assertEqual([], br.asked_qualification_problems("client", rec, root / "sigdb/symbols", root))
            rec_bad_c = {**rec, "constants": {"body/render.instances": "0x98"}}
            bad_probs = br.asked_qualification_problems("client", rec_bad_c, root / "sigdb/symbols", root)
            self.assertEqual(len(bad_probs), 1, bad_probs)
            self.assertIn("body/render.instances", bad_probs[0])

    def test_dynamic_qualified_prefix_and_non_feature_guards_are_checked(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            self._tree(
                root,
                client_features={"render.night_light": {"symbols": [], "constants": []}},
                native_files={
                    "native/services/nightlight/nightlight.cpp": (
                        'std::string q = std::string("qualified/") + f;\n'
                        'part("render.night_light");\n'
                    ),
                    "native/services/tools/tools.cpp": (
                        '// comment mentioning "qualified/comment.only"\n'
                        'bool a = api->feature("qualified/tools.presentation");\n'
                        'bool b = api->feature("qualified/dllmod.binding");\n'
                    ),
                },
            )
            rec = {
                "verified": True, "steam_build": 27410447, "sha256": self.SHA,
                "features": {"render.night_light": True}, "constants": {},
            }
            probs = br.asked_qualification_problems("client", rec, root / "sigdb/symbols", root)
            text = "\n".join(probs)
            self.assertIn("render.night_light", text)
            self.assertIn("tools.presentation", text)
            self.assertNotIn("comment.only", text)
            self.assertNotIn("dllmod.binding", text)


class RepositoryRecords(unittest.TestCase):
    def test_newest_records_list_every_declared_name(self):
        """sigdb gained a name and the record did not: run build_record.py <side> <exe> --refresh."""
        ok, lines = br.check()
        self.assertTrue(ok, "\n".join(lines))


if __name__ == "__main__":
    unittest.main()
