#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of the registry freeze (Kiln 1.0 item 1): ids.lock.json format 2, the rules a stable registry keeps, the freeze step
0.x -> 1.0.0, Kiln's own declared registries in the lock, and the comparison with a published baseline.

Every test here builds made-up trees in temporary folders (no repository file is read or written), so the module is quick and
needs nothing but Python 3.10+ (git only for the git-ref case, skipped when git is missing).

    python3 -I tools/registrygen/tests/test_freeze.py        (exit 0 = every test passed)
"""
import copy
import contextlib
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE))

import registrygen as rg  # noqa: E402
from test_registrygen import MINI, Tree, migration  # noqa: E402

CREATURE = {
    "registrySchema": 1, "registry": "creatureState", "version": "0.1.0", "stability": "experimental", "experimentalId": "KILNX032",
    "doc": "One creature's live values.", "kind": "instance", "key": "entity",
    "fields": {
        "health": {"type": "int", "min": 0, "max": 1000000, "ops": "number", "holds": ["pin", "min"], "cadence": "step",
                   "replicates": "none", "doc": "Health points.", "state": "proven"},
        "invulnerable": {"type": "bool", "ops": "set", "holds": ["pin"], "cadence": "inline", "save": "session"},
        "faction": {"type": "enum", "values": ["wild", "friendly"], "ops": "set", "reason": "not traced yet"},
    },
    "actions": {
        "damage": {"doc": "Damages the creature.", "arguments": {
            "amount": {"type": "int", "min": 1, "max": 100},
            "reaction": {"type": "enum", "values": ["none", "light"], "required": False},
            "aggro": {"type": "number", "min": 0, "max": 10, "required": False}},
            "receipt": {"dealt": "int"}},
        "heal": {"doc": "Heals it.", "arguments": {"amount": {"type": "int", "min": 1, "max": 100}}, "pending": True,
                 "reason": "no lab yet"},
    },
}

DECLARED = {
    "registrySchema": 1, "registry": "kiln:demo", "declaredBy": "kiln", "typeName": "KilnDemo", "version": "0.1.0",
    "stability": "experimental", "experimentalId": "KILNX031", "backend": "kiln",
    "doc": "A made-up declared registry of Kiln's.", "ids": {"game": "(none)", "mod": "kiln:<name>", "rule": "One per demo."},
    "entry": {"add": False, "remove": False}, "raw": "refused", "applies": "now",
    "fields": {
        "speed": {"type": "float", "min": 0, "max": 10, "ops": "number", "default": 1, "joinedClient": "serverOnly"},
        "mode": {"type": "enum", "values": ["a", "b"], "ops": "set", "joinedClient": "serverOnly"},
        "parts": {"type": "struct", "fields": {"n": {"type": "int", "min": 0, "max": 5, "ops": "number", "joinedClient": "now"}}},
        "items": {"type": "list", "of": {"type": "ref", "registry": "things"}, "ops": "list", "maxItems": 4,
                  "joinedClient": "serverOnly"},
    },
}


def stable(schema, version="1.0.0"):
    s = copy.deepcopy(schema)
    s["stability"] = "stable"
    s.pop("experimentalId", None)
    s["version"] = version
    return s


def bump(schema, version, change=None):
    s = copy.deepcopy(schema)
    s["version"] = version
    if change:
        change(s)
    return s


class FreezeTree(Tree):
    """A made-up root: things (definitions), optionally creatureState (instance) and kiln:demo (declared)."""

    def __init__(self, schema=None, instance=None, declared=None, lock=None):
        super().__init__(schema or MINI, lock)
        if instance is not None:
            self.write(instance, instance["registry"])
        if declared is not None:
            self.declare(declared)

    def declare(self, d):
        folder = self.root / "schema" / "registry" / "kiln"
        folder.mkdir(exist_ok=True)
        (folder / (d["registry"].split(":", 1)[1] + ".json")).write_text(json.dumps(d))

    def lock_text(self):
        return (self.root / "schema" / "registry" / "ids.lock.json").read_text()

    def put_lock(self, lock):
        (self.root / "schema" / "registry" / "ids.lock.json").write_text(json.dumps(lock))

    def model(self):
        return rg.load(self.root)

    def refusals(self):
        return rg.transition(self.model(), rg.read_lock(self.root))[0]

    def errs(self):
        return rg.lock_errors(self.model(), rg.read_lock(self.root))

    def snapshot(self):
        """A copy of the root as it is now: a published baseline."""
        dst = Path(tempfile.mkdtemp(prefix="registrygen-baseline-"))
        shutil.copytree(self.root / "schema", dst / "schema")
        return dst


class Base(unittest.TestCase):
    def setUp(self):
        # TMPDIR can be inside a runner checkout. A fixture sees only its own Git history.
        env = patch.dict(os.environ, GIT_CEILING_DIRECTORIES=str(Path(tempfile.gettempdir()).resolve()),
                         GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
        env.start()
        self.addCleanup(env.stop)
        for key in ("GIT_DIR", "GIT_COMMON_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY"):
            os.environ.pop(key, None)

    def tree(self, **kw):
        t = FreezeTree(**kw)
        self.addCleanup(t.close)
        return t

    def frozen(self, **kw):
        """A format-2 tree whose things (and creatureState, kiln:demo when given) went stable at 1.0.0."""
        t = self.tree(**kw)
        rg.update_lock(t.root)
        rg.update_lock(t.root, fmt=2)
        t.write(stable(kw.get("schema") or MINI))
        if kw.get("instance"):
            t.write(stable(kw["instance"]), kw["instance"]["registry"])
        if kw.get("declared"):
            t.declare(stable(kw["declared"]))
        rg.update_lock(t.root)
        return t

    def assertRefused(self, t, needle, msg=None):
        r = t.refusals()
        self.assertTrue(any(needle in e for e in r), msg or r)
        with self.assertRaises(rg.LockError, msg=msg):
            rg.update_lock(t.root)

    def assertAccepted(self, t, msg=None):
        self.assertEqual(t.refusals(), [], msg)
        rg.update_lock(t.root)
        self.assertEqual(t.errs(), [], msg)


# ---------------------------------------------------------------- format 1 keeps working (the 0.x tool)

class LegacyFormat(Base):
    def test_a_legacy_lock_cannot_invent_a_break_or_change_the_launcher_kind(self):
        t = self.tree()
        rg.update_lock(t.root)
        t.write(bump(MINI, "0.1.1"))
        original = rg.update_lock(t.root)
        migration(t, "0.1.0", "0.1.1")
        for key, change in (
                ("breaking", lambda r: r["history"][-1].update(breaking=True)),
                ("kind", lambda r: r.update(kind="assets")),
                ("id", lambda r: r["fields"]["color"].update(id=1)),
                ("since", lambda r: r["fields"]["color"].update(since="0.1.2"))):
            with self.subTest(key=key):
                lock = copy.deepcopy(original)
                change(lock["registries"]["things"])
                t.put_lock(lock)
                self.assertRefused(t, key)

    def test_the_lock_stays_format_1_and_byte_identical(self):
        t = self.tree(instance=CREATURE, declared=DECLARED)
        rg.update_lock(t.root)
        first = t.lock_text()
        lock = json.loads(first)
        self.assertEqual(lock["format"], 1)
        self.assertEqual(sorted(lock), ["doc", "format", "registries", "retiredRegistries"])
        self.assertEqual(lock["doc"], rg.LOCK_DOC)
        self.assertNotIn("stability", lock["registries"]["things"])
        rg.update_lock(t.root)
        self.assertEqual(first, t.lock_text())  # no auto-upgrade, no churn

    def test_a_stable_1x_version_needs_format_2(self):
        t = self.tree(schema=stable(MINI))
        with self.assertRaises(rg.LockError) as e:
            rg.update_lock(t.root)
        self.assertIn("format 2", str(e.exception))

    def test_an_experimental_1x_version_keeps_the_0x_tool_rules(self):
        t = self.tree(schema=bump(MINI, "1.0.0"))     # other suites' fixtures use 1.0.0 as any version
        rg.update_lock(t.root)
        self.assertEqual(t.lock()["format"], 1)
        t.write(bump(MINI, "1.1.0", lambda x: x["fields"]["size"].__setitem__("max", 5)))
        self.assertRefused(t, "2.0.0")                 # its major is its breaking line, as before

    def test_a_1x_version_already_in_a_format_1_lock_needs_format_2(self):
        t = self.tree()
        rg.update_lock(t.root)
        lock = t.lock()
        lock["registries"]["things"]["version"] = "1.0.0"
        lock["registries"]["things"]["history"].append({"version": "1.0.0", "breaking": True})
        t.put_lock(lock)
        migration(t, "0.1.0", "1.0.0")
        t.write(bump(MINI, "1.0.0"))
        self.assertAccepted(t)                         # experimental: the 0.x tool's old rules
        t.write(stable(MINI, "1.0.0"))
        self.assertTrue(any("format 2" in e for e in t.refusals()), t.refusals())

    def test_a_stable_registry_takes_no_breaking_step_even_with_its_migration(self):
        s = stable(MINI, "0.1.0")           # what gameFunctions is today: stable at 0.x, format 1
        t = self.tree(schema=s)
        rg.update_lock(t.root)
        t.write(bump(s, "0.2.0", lambda x: x["fields"]["size"].__setitem__("max", 5)))
        migration(t, "0.1.0", "0.2.0")
        self.assertRefused(t, "stable")
        t.write(bump(s, "0.2.0"))           # a bare breaking step, nothing changed
        self.assertRefused(t, "stable")

    def test_a_stable_registry_still_takes_additions_in_format_1(self):
        s = stable(MINI, "0.1.0")
        t = self.tree(schema=s)
        rg.update_lock(t.root)
        t.write(bump(s, "0.1.1", lambda x: x["fields"].__setitem__(
            "weight", {"type": "int", "min": 0, "max": 9, "applies": "now", "ops": "number"})))
        self.assertAccepted(t)

    def test_a_stable_registry_retires_nothing(self):
        t = self.tree(schema=stable(MINI, "0.1.0"))
        rg.update_lock(t.root)
        with self.assertRaises(rg.LockError) as e:
            rg.retire(t.root, "things.color", "0.2.0")
        self.assertIn("stable", str(e.exception))

    def test_a_stable_declared_registry_needs_format_2(self):
        t = self.tree(declared=stable(DECLARED, "0.1.0"))
        self.assertTrue(any("kiln:demo" in e and "format 2" in e for e in t.refusals()), t.refusals())


# ---------------------------------------------------------------- the opt-in upgrade

class Upgrade(Base):
    def test_shared_timing_missing_from_a_legacy_lock_is_recovered(self):
        s = copy.deepcopy(MINI)
        s["fields"]["parts"]["joinedClient"] = "worldLoad"
        t = self.tree(schema=s)
        lock = rg.update_lock(t.root)
        for p in ("parts.a", "parts.b"):
            lock["registries"]["things"]["fields"][p].pop("joinedClient")
        t.put_lock(lock)
        self.assertEqual(t.errs(), [])
        base = rg._freeze().baseline_from_dir(t.root)
        rg.update_lock(t.root, fmt=2)
        newer = stable(s)
        newer["fields"]["parts"]["joinedClient"] = "restart"
        t.write(newer)
        self.assertTrue(any("joinedClient" in e for e in rg._freeze().baseline_errors(t.model(), t.lock(), base)))
        self.assertRefused(t, "joinedClient")
        t.write(stable(s))
        self.assertAccepted(t)
        self.assertEqual(t.lock()["registries"]["things"]["fields"]["parts.a"]["joinedClient"], "worldLoad")

    def history_tree(self):
        """things went 0.1.0 -> 0.2.0 (breaking, color retired, with its migration), like difficultyUi's real step."""
        t = self.tree(instance=CREATURE, declared=DECLARED)
        rg.update_lock(t.root)
        s = bump(MINI, "0.2.0", lambda x: x["fields"].pop("color"))
        t.write(s)
        migration(t, "0.1.0", "0.2.0")
        rg.retire(t.root, "things.color", "0.2.0")
        rg.update_lock(t.root)
        self.assertEqual(t.errs(), [])
        return t

    def test_the_upgrade_keeps_every_id_version_history_and_retired_name(self):
        t = self.history_tree()
        before = t.lock()
        native_before = rg.render(t.model(), rg.read_lock(t.root))
        rg.update_lock(t.root, fmt=2)
        after = t.lock()
        self.assertEqual(after["format"], 2)
        self.assertEqual(list(after["registries"]), list(before["registries"]))
        self.assertEqual(after["retiredRegistries"], before["retiredRegistries"])
        for name, old in before["registries"].items():
            new = after["registries"][name]
            for k in ("id", "version", "since", "history", "retired"):
                self.assertEqual(new[k], old[k], (name, k))
            self.assertEqual(list(new["fields"]), list(old["fields"]))
            for path, f in old["fields"].items():
                self.assertEqual({k: new["fields"][path][k] for k in f}, f, (name, path))  # every recorded key kept as it was
        self.assertEqual(rg.render(t.model(), rg.read_lock(t.root)), native_before)  # the generated files do not change
        self.assertEqual(t.errs(), [])
        # the historical step keeps needing its migration
        (t.root / "schema" / "registry" / "migrations" / "things-0.1.0-0.2.0.json").unlink()
        self.assertTrue(any("things-0.1.0-0.2.0.json" in e for e in t.refusals()), t.refusals())

    def test_the_upgrade_records_the_contract_and_the_declared_registries(self):
        t = self.tree(instance=CREATURE, declared=DECLARED)
        rg.update_lock(t.root)
        rg.update_lock(t.root, fmt=2)
        lock = t.lock()
        things = lock["registries"]["things"]
        self.assertEqual(things["stability"], "experimental")
        self.assertNotIn("frozen", things)
        c = things["contract"]
        self.assertEqual((c["kind"], c["typeName"], c["raw"], c["entry"]["add"], c["entry"]["remove"]),
                         ("definitions", "Thing", "allowed", True, "hidden"))
        self.assertEqual(c["ids"], {k: MINI["ids"][k] for k in ("game", "mod", "rule")})
        self.assertEqual(c["editsPerCall"], rg.DEFAULT_EDITS_PER_CALL)
        self.assertEqual(things["fields"]["tags"]["registry"], "things")  # a ref's target is part of the contract
        cs = lock["registries"]["creatureState"]
        self.assertEqual((cs["contract"]["kind"], cs["contract"]["key"], cs["contract"]["side"]), ("instance", "entity", "server"))
        self.assertEqual(cs["actions"]["damage"]["arguments"]["amount"], {"type": "int", "required": True, "min": 1, "max": 100})
        self.assertEqual(cs["actions"]["damage"]["receipt"], {"dealt": "int"})
        self.assertTrue(cs["actions"]["heal"]["pending"])
        self.assertEqual(cs["fields"]["health"]["holds"], ["min", "pin"])
        self.assertNotIn("state", cs["fields"]["health"])          # proof state is not contract
        self.assertNotIn("reason", cs["actions"]["heal"])
        demo = lock["declared"]["kiln:demo"]
        self.assertEqual((demo["version"], demo["stability"]), ("0.1.0", "experimental"))
        self.assertEqual(sorted(demo["fields"]), ["items", "mode", "parts.n", "speed"])
        self.assertEqual(demo["fields"]["speed"]["default"], 1)
        self.assertEqual(demo["fields"]["items"]["registry"], "things")
        self.assertNotIn("kiln:demo", lock["registries"])           # never a runtime id
        def keys(o):
            return [k for k, v in o.items() for k in [k] + keys(v)] if isinstance(o, dict) else []
        self.assertNotIn("id", keys(lock["declared"]))

    def test_the_upgrade_is_idempotent(self):
        t = self.history_tree()
        rg.update_lock(t.root, fmt=2)
        first = t.lock_text()
        rg.update_lock(t.root)
        self.assertEqual(first, t.lock_text())
        rg.update_lock(t.root, fmt=2)
        self.assertEqual(first, t.lock_text())

    def test_the_upgrade_waits_for_a_current_lock(self):
        t = self.tree()
        rg.update_lock(t.root)
        t.write(bump(MINI, "0.1.1", lambda x: x["fields"].__setitem__(
            "weight", {"type": "int", "min": 0, "max": 9, "applies": "now", "ops": "number"})))
        first = t.lock_text()
        with self.assertRaises(rg.LockError) as e:
            rg.update_lock(t.root, fmt=2)
        self.assertIn("registrygen.py lock", str(e.exception))
        self.assertEqual(first, t.lock_text())

    def test_no_downgrade_and_no_unknown_format(self):
        t = self.tree()
        rg.update_lock(t.root)
        rg.update_lock(t.root, fmt=2)
        with self.assertRaises(rg.LockError):
            rg.update_lock(t.root, fmt=1)
        lock = t.lock()
        lock["format"] = 3
        t.put_lock(lock)
        self.assertTrue(any("format" in e for e in t.refusals()), t.refusals())

    def test_the_command_line_upgrade(self):
        t = self.tree()
        rg.update_lock(t.root)
        self.assertEqual(rg.main(["--root", str(t.root), "lock", "--format", "2"]), 0)
        self.assertEqual(t.lock()["format"], 2)

    def test_a_registry_stable_at_0x_stays_stable(self):
        """gameFunctions' case: stable at 0.1.x before the conversion."""
        s = stable(MINI, "0.1.0")
        t = self.tree(schema=s)
        rg.update_lock(t.root)
        rg.update_lock(t.root, fmt=2)
        lr = t.lock()["registries"]["things"]
        self.assertEqual((lr["stability"], lr["frozen"]), ("stable", "0.1.0"))
        t.write(bump(s, "0.1.1", lambda x: x["fields"].__setitem__(
            "weight", {"type": "int", "min": 0, "max": 9, "applies": "now", "ops": "number"})))
        self.assertAccepted(t)
        t.write(bump(s, "0.2.0", lambda x: x["fields"]["size"].__setitem__("max", 5)))
        migration(t, "0.1.1", "0.2.0")
        self.assertRefused(t, "stable")
        s2 = bump(s, "1.0.0", lambda x: x["fields"].__setitem__(
            "weight", {"type": "int", "min": 0, "max": 9, "applies": "now", "ops": "number"}))
        t.write(s2)
        self.assertAccepted(t)
        self.assertEqual(t.lock()["registries"]["things"]["history"][-1], {"version": "1.0.0", "freeze": True})


# ---------------------------------------------------------------- the freeze step and the stable rules

class FreezeStep(Base):
    def test_asset_local_timing_is_recorded_even_without_a_side_override(self):
        asset = {"kind": "enum", "applies": "restart", "ops": "none", "readOnly": True, "values": ["model"]}
        changed = dict(asset, joinedClient="localOnly")
        add, brk = rg._freeze().field_change(asset, changed)
        self.assertTrue(add)
        self.assertFalse(brk)
        self.assertTrue(rg._freeze().field_change(changed, asset)[1])

    def test_numeric_set_to_number_adds_relative_ops_but_not_the_reverse(self):
        s, d = copy.deepcopy(MINI), copy.deepcopy(DECLARED)
        s["fields"]["size"]["ops"] = d["fields"]["speed"]["ops"] = "set"
        t = self.tree(schema=s, declared=d)
        rg.update_lock(t.root)
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        t.write(bump(MINI, "0.1.1"))
        self.assertAccepted(t)
        rg.update_lock(t.root, fmt=2)
        t.write(stable(MINI))
        t.declare(stable(DECLARED))
        self.assertAccepted(t)
        fz = rg._freeze()
        self.assertEqual(fz.baseline_errors(t.model(), t.lock(), fz.baseline_from_dir(base)), [])
        t.write(stable(s, "1.0.1"))
        t.declare(stable(d, "1.0.1"))
        for name in ("things.size", "kiln:demo.speed"):
            self.assertTrue(any(name in e and "ops" in e for e in t.refusals()), t.refusals())

    def test_map_keys_and_field_units(self):
        s = copy.deepcopy(MINI)
        s["fields"]["size"]["unit"] = "m"
        s["fields"]["color"]["nullValue"] = "red"
        s["fields"]["parts"]["formula"] = "part.score"
        s["fields"]["configs"] = {"type": "map", "keys": "configId", "tier": "raw", "ops": "number",
                                   "applies": "now", "modAttributeKeys": True}
        t = self.frozen(schema=s)
        for field, key in (("configs", "modAttributeKeys"), ("size", "unit"), ("color", "nullValue"), ("parts", "formula")):
            with self.subTest(key=key):
                newer = stable(s, "1.0.1")
                newer["fields"][field].pop(key)
                t.write(newer)
                self.assertRefused(t, key)
        wider = stable(s, "1.0.1")
        wider["fields"]["configs"]["addsKeys"] = True
        t.write(wider)
        self.assertAccepted(t)

    def test_timing_added_to_an_unknown_field_is_recorded(self):
        t = self.frozen()
        s = stable(MINI)
        s["fields"]["size"]["joinedClient"] = "worldLoad"
        t.write(s)
        self.assertRefused(t, "version bump")
        t.write(bump(s, "1.0.1"))
        self.assertAccepted(t)
        self.assertEqual(t.lock()["registries"]["things"]["fields"]["size"]["joinedClient"], "worldLoad")

    def test_function_parameter_and_tap_contracts(self):
        fz = rg._freeze()
        spec = {"params": [{"name": "x", "type": "opaquePtr", "reg": "rcx", "size": 8}],
                "taps": [{"name": "after", "symbol": "demo/After", "mutatesMemory": True}]}
        def contract(s):
            return fz.field_contract(rg.Row("demo", "f", "function", "now", "none", True, s))
        for part, key, value in (("params", "size", 4), ("params", "mutable", False),
                                 ("taps", "symbol", "demo/Other"), ("taps", "mutatesMemory", False)):
            with self.subTest(key=key):
                changed = copy.deepcopy(spec)
                changed[part][0][key] = value
                self.assertTrue(fz.field_change(contract(spec), contract(changed))[1])

    def upgraded(self, **kw):
        t = self.tree(**kw)
        rg.update_lock(t.root)
        rg.update_lock(t.root, fmt=2)
        return t

    def test_an_additive_freeze_needs_no_migration(self):
        t = self.upgraded()
        ids = {p: f["id"] for p, f in t.lock()["registries"]["things"]["fields"].items()}
        s = stable(MINI)
        s["fields"]["size"]["max"] = 20
        s["fields"]["weight"] = {"type": "int", "min": 0, "max": 9, "applies": "now", "ops": "number"}
        t.write(s)
        self.assertAccepted(t)
        lr = t.lock()["registries"]["things"]
        self.assertEqual(lr["history"][-1], {"version": "1.0.0", "freeze": True})
        self.assertEqual((lr["stability"], lr["frozen"], lr["version"]), ("stable", "1.0.0", "1.0.0"))
        self.assertEqual({p: lr["fields"][p]["id"] for p in ids}, ids)
        self.assertEqual(rg.migration_steps(t.model(), t.lock()), [])
        self.assertFalse((t.root / "schema" / "registry" / "migrations").exists())

    def test_a_breaking_edit_is_no_freeze(self):
        cases = {
            "narrower": lambda s: s["fields"]["size"].__setitem__("max", 5),
            "value gone": lambda s: s["fields"]["color"].__setitem__("values", ["red"]),
            "later": lambda s: s["fields"]["color"].__setitem__("applies", "restart"),
            "raw refused": lambda s: s.__setitem__("raw", "refused"),
            "no adds": lambda s: s["entry"].__setitem__("add", False),
            "renamed type": lambda s: s.__setitem__("typeName", "Stuff"),
        }
        for name, change in cases.items():
            t = self.upgraded()
            s = stable(MINI)
            change(s)
            t.write(s)
            migration(t, "0.1.0", "1.0.0")  # a migration file does not make a breaking freeze acceptable
            self.assertRefused(t, "freeze", name)

    def test_a_freeze_lands_on_stable_1_0_0(self):
        t = self.upgraded()
        t.write(bump(MINI, "1.0.0"))                 # 1.x but still experimental
        self.assertRefused(t, "stable")
        t.write(stable(MINI, "1.2.0"))               # the freeze step lands on 1.0.0
        self.assertRefused(t, "1.0.0")
        t.write(stable(MINI, "0.1.1"))               # a new stable registry line starts at 1.0.0
        self.assertRefused(t, "1.0.0")

    def test_a_stable_registry_stays_stable(self):
        t = self.frozen()
        t.write(bump(MINI, "1.0.1"))                 # experimental again
        self.assertRefused(t, "stays stable")
        lock = t.lock()                              # the lock rewritten to say experimental: its own history says freeze
        lock["registries"]["things"]["stability"] = "experimental"
        lock["registries"]["things"].pop("frozen")
        t.put_lock(lock)
        self.assertTrue(t.refusals(), "a lock that hides its freeze is refused")

    def test_a_stable_registry_takes_no_breaking_step(self):
        t = self.frozen()
        t.write(bump(stable(MINI), "2.0.0", lambda x: x["fields"]["size"].__setitem__("max", 5)))
        migration(t, "1.0.0", "2.0.0")
        self.assertRefused(t, "stable")
        t.write(bump(stable(MINI), "2.0.0"))
        self.assertRefused(t, "stable")
        t.write(bump(stable(MINI), "1.0.1", lambda x: x["fields"].pop("color")))
        self.assertRefused(t, "things.color")
        with self.assertRaises(rg.LockError):
            rg.retire(t.root, "things.color", "2.0.0")

    def test_valid_expansions_of_a_stable_registry(self):
        narrow = copy.deepcopy(MINI)
        narrow["entry"] = {"add": False, "remove": False}
        narrow["raw"] = "refused"
        narrow["side"] = "server"
        t = self.frozen(schema=narrow)
        s = stable(narrow, "1.1.0")
        s["entry"] = {"add": True, "remove": "hidden"}
        s["raw"] = "allowed"
        s["editsPerCall"] = rg.DEFAULT_EDITS_PER_CALL * 2
        s["traits"] = {"shiny": "a shiny thing"}
        s["aliases"] = {"bigness": {"of": "size", "doc": "Another name.", "since": "1.1.0"}}
        s["fields"]["size"]["max"] = 20
        s["fields"]["color"]["values"] = ["red", "blue", "green"]
        s["fields"]["size"]["applies"] = "now"
        s["fields"]["weight"] = {"type": "int", "min": 0, "max": 9, "applies": "now", "ops": "number"}
        s.pop("side")                                            # server -> both
        t.write(s)
        self.assertAccepted(t)
        c = t.lock()["registries"]["things"]["contract"]
        self.assertEqual((c["raw"], c["entry"]["add"], c["traits"], c["aliases"]), ("allowed", True, ["shiny"], {"bigness": "size"}))

    def test_registry_contract_breaks(self):
        base = copy.deepcopy(MINI)
        base["traits"] = {"shiny": "a shiny thing", "dull": "a dull one"}
        base["aliases"] = {"bigness": {"of": "size", "doc": "Another name.", "since": "0.1.0"},
                           "hue": {"of": "color", "doc": "Another name.", "since": "0.1.0"}}
        base["editsPerCall"] = rg.DEFAULT_EDITS_PER_CALL * 2
        cases = {
            "alias gone": lambda s: s["aliases"].pop("hue"),
            "alias retargeted": lambda s: s["aliases"]["bigness"].__setitem__("of", "fixed"),
            "trait gone": lambda s: s["traits"].pop("dull"),
            "entry add off": lambda s: s["entry"].__setitem__("add", False),
            "entry remove changed": lambda s: s["entry"].__setitem__("remove", "disabled"),
            "raw refused": lambda s: s.__setitem__("raw", "refused"),
            "fewer edits per call": lambda s: s.__setitem__("editsPerCall", rg.DEFAULT_EDITS_PER_CALL),
            "type renamed": lambda s: s.__setitem__("typeName", "Stuff"),
            "struct type renamed": lambda s: s["fields"]["parts"].__setitem__("typeName", "ThingBits"),
            "list element renamed": lambda s: s["fields"]["rows"]["of"].__setitem__("typeName", "ThingLine"),
            "enum renamed": lambda s: s["fields"]["color"].__setitem__("typeName", "ThingShade"),
            "property renamed": lambda s: s["fields"]["size"].__setitem__("csName", "Bigness2"),
            "ref retargeted": lambda s: s["fields"]["tags"]["of"].__setitem__("registry", "templates"),
            "game id form": lambda s: s["ids"].__setitem__("game", "game:<other>"),
            "id rule": lambda s: s["ids"].__setitem__("rule", "Upper-case names."),
            "alias since": lambda s: s["aliases"]["hue"].__setitem__("since", "0.0.1"),
            "side narrowed": lambda s: s.__setitem__("side", "server"),
        }
        for name, change in cases.items():
            with self.subTest(case=name, line="stable"):
                t = self.frozen(schema=base, instance=CREATURE)
                t.write(bump(stable(base), "1.1.0", change))
                self.assertRefused(t, "stable", name)
            with self.subTest(case=name, line="experimental, same minor"):
                t = self.upgraded(schema=base, instance=CREATURE)
                t.write(bump(base, "0.1.1", change))
                self.assertRefused(t, "0.2.0", name)
            with self.subTest(case=name, line="experimental breaking step"):
                t = self.upgraded(schema=base, instance=CREATURE)
                t.write(bump(base, "0.2.0", change))
                migration(t, "0.1.0", "0.2.0")
                self.assertAccepted(t, name)

    def test_proven_state_is_not_a_contract_change(self):
        t = self.frozen(instance=CREATURE)
        s = stable(CREATURE)
        s["fields"]["faction"].pop("reason")
        s["fields"]["faction"]["state"] = "proven"
        s["actions"]["heal"].pop("reason")
        s["actions"]["heal"]["state"] = "proven"
        s["actions"]["damage"]["doc"] = "Damages the creature through the game's own hit."
        s["actions"]["damage"]["arguments"]["amount"]["doc"] = "Health points."
        t.write(s, "creatureState")
        self.assertEqual(t.errs(), [])  # same version, nothing pending: not a contract change

    def test_action_contracts(self):
        def arg(s, a, n, spec):
            s["actions"][a]["arguments"][n] = spec
        additive = {
            "new action": lambda s: s["actions"].__setitem__("calm", {"doc": "Calms it.", "arguments": {}}),
            "new optional argument at the end": lambda s: arg(s, "damage", "silent", {"type": "bool", "required": False}),
            "required -> optional": lambda s: s["actions"]["damage"]["arguments"]["amount"].__setitem__("required", False),
            "wider range": lambda s: s["actions"]["damage"]["arguments"]["amount"].update(min=0, max=1000),
            "bound removed": lambda s: s["actions"]["damage"]["arguments"]["aggro"].pop("max"),
            "enum value appended": lambda s: s["actions"]["damage"]["arguments"]["reaction"].__setitem__(
                "values", ["none", "light", "heavy"]),
            "receipt field added": lambda s: s["actions"]["damage"]["receipt"].__setitem__("killed", "bool"),
        }
        breaking = {
            "action gone": lambda s: s["actions"].pop("heal"),
            "argument gone": lambda s: s["actions"]["damage"]["arguments"].pop("aggro"),
            "new required argument": lambda s: arg(s, "damage", "source", {"type": "key"}),
            "optional -> required": lambda s: s["actions"]["damage"]["arguments"]["aggro"].__setitem__("required", True),
            "argument retyped": lambda s: s["actions"]["damage"]["arguments"]["amount"].__setitem__("type", "number"),
            "narrower": lambda s: s["actions"]["damage"]["arguments"]["amount"].__setitem__("max", 50),
            "enum reordered": lambda s: s["actions"]["damage"]["arguments"]["reaction"].__setitem__("values", ["light", "none"]),
            "enum value gone": lambda s: s["actions"]["damage"]["arguments"]["reaction"].__setitem__("values", ["none"]),
            "receipt field gone": lambda s: s["actions"]["damage"].__setitem__("receipt", {}),
            "receipt field retyped": lambda s: s["actions"]["damage"]["receipt"].__setitem__("dealt", "number"),
            "pending changed": lambda s: s["actions"]["heal"].__setitem__("pending", False),
            "arguments reordered": lambda s: s["actions"]["damage"].__setitem__("arguments", dict(
                reversed(list(s["actions"]["damage"]["arguments"].items())))),
            "optional argument inserted": lambda s: s["actions"]["damage"].__setitem__("arguments", {
                "amount": s["actions"]["damage"]["arguments"]["amount"], "silent": {"type": "bool", "required": False},
                **{k: v for k, v in s["actions"]["damage"]["arguments"].items() if k != "amount"}}),
        }
        for name, change in additive.items():
            with self.subTest(additive=name):
                t = self.frozen(instance=CREATURE)
                t.write(bump(stable(CREATURE), "1.1.0", change), "creatureState")
                self.assertAccepted(t, name)
        for name, change in breaking.items():
            with self.subTest(breaking=name):
                t = self.frozen(instance=CREATURE)
                t.write(bump(stable(CREATURE), "1.1.0", change), "creatureState")
                self.assertRefused(t, "stable", name)
        t = self.frozen(instance=CREATURE)
        t.write(bump(stable(CREATURE), "1.0.0", additive["new action"]), "creatureState")
        self.assertRefused(t, "version bump")  # an addition is a change: it needs a version
        self.assertRefused(t, "creatureState's actions")  # and the refusal names what changed

    def test_separate_csharp_builders_keep_their_action_and_required_inputs(self):
        # A swap of two same-signature builders preserves the API inventory but sends the wrong request.
        # Exercise the lock independently of the generator's validation of the new builder syntax.
        fz = rg._freeze()
        reg = rg.Registry("creatureState", "creatureState.json", copy.deepcopy(CREATURE))
        actions = reg.doc["actions"]
        for action in actions.values():
            action["arguments"] = {}
        key_only = fz.registry_contract(reg)
        old_wire = fz.action_contracts(reg)
        for key, method in (("damage", "Strike"), ("heal", "Restore")):
            actions[key].update(csBuilder=method, arguments={
                "amount": {"type": "int", "required": False, "csRequired": True},
                "reason": {"type": "string", "required": False}})
        published = fz.registry_contract(reg)
        wire = fz.action_contracts(reg)
        self.assertFalse(fz.actions_change(old_wire, wire)[1])
        self.assertFalse(fz.registry_change(key_only, published)[1])
        self.assertFalse(wire["damage"]["arguments"]["amount"]["required"])
        for case, change in {
            "swap": lambda a: (a["damage"].update(csBuilder="Restore"), a["heal"].update(csBuilder="Strike")),
            "rename": lambda a: a["damage"].update(csBuilder="Hit"),
            "remove": lambda a: (a["damage"].pop("csBuilder"), a["damage"]["arguments"]["amount"].pop("csRequired")),
            "tighten": lambda a: a["damage"]["arguments"]["reason"].update(csRequired=True),
        }.items():
            with self.subTest(case=case):
                changed = copy.deepcopy(reg)
                change(changed.doc["actions"])
                self.assertEqual(fz.action_contracts(changed), wire)
                self.assertTrue(any("damage" in e for e in fz.registry_change(published, fz.registry_contract(changed))[1]))
        actions["damage"]["arguments"]["source"] = {"type": "key", "required": False}
        self.assertFalse(fz.registry_change(published, fz.registry_contract(reg))[1])
        self.assertFalse(fz.actions_change(wire, fz.action_contracts(reg))[1])
        # As with wire arguments, loosening a requirement is additive if callers keep their positions.
        args = actions["damage"]["arguments"]
        args.pop("source")
        args["reason"]["csRequired"] = True
        both = fz.registry_contract(reg)
        self.assertFalse(fz.registry_change(both, published)[1])
        args["amount"].pop("csRequired")
        self.assertTrue(fz.registry_change(both, fz.registry_contract(reg))[1])  # reason now precedes amount

    def test_instance_field_capabilities(self):
        additive = {
            "hold added": lambda s: s["fields"]["health"].__setitem__("holds", ["pin", "min", "max"]),
            "replicates now": lambda s: s["fields"]["health"].__setitem__("replicates", "kiln"),
            "transactional": lambda s: s["fields"]["health"].__setitem__("transactional", True),
        }
        breaking = {
            "hold gone": lambda s: s["fields"]["health"].__setitem__("holds", ["pin"]),
            "cadence": lambda s: s["fields"]["health"].__setitem__("cadence", "change"),
            "save": lambda s: s["fields"]["invulnerable"].__setitem__("save", "world"),
            "hold limit": lambda s: s["fields"]["health"].__setitem__("holdLimit", "step"),
        }
        for name, change in additive.items():
            with self.subTest(additive=name):
                t = self.frozen(instance=CREATURE)
                t.write(bump(stable(CREATURE), "1.1.0", change), "creatureState")
                self.assertAccepted(t, name)
        for name, change in breaking.items():
            with self.subTest(breaking=name):
                t = self.frozen(instance=CREATURE)
                t.write(bump(stable(CREATURE), "1.1.0", change), "creatureState")
                self.assertRefused(t, "stable", name)

    def test_experimental_registries_keep_their_breaking_steps(self):
        t = self.upgraded(instance=CREATURE)
        t.write(bump(MINI, "0.2.0", lambda s: s["fields"]["size"].__setitem__("max", 5) or s["fields"].pop("color")))
        migration(t, "0.1.0", "0.2.0")
        rg.retire(t.root, "things.color", "0.2.0")
        t.write(bump(CREATURE, "0.2.0", lambda s: s["actions"].pop("heal")), "creatureState")
        migration(t, "0.1.0", "0.2.0", name="creatureState")
        self.assertAccepted(t)
        self.assertEqual(t.lock()["registries"]["things"]["history"][-1], {"version": "0.2.0", "breaking": True})
        t.write(bump(MINI, "0.2.1", lambda s: s["fields"]["size"].__setitem__("max", 4) or s["fields"].pop("color")))
        self.assertRefused(t, "0.3.0")   # still one breaking line at a time

    def test_an_action_cannot_reuse_a_retired_gate_field(self):
        t = self.upgraded(instance=CREATURE)
        creature = bump(CREATURE, "0.2.0", lambda d: d["fields"].pop("health"))
        creature["actions"]["health"] = {"doc": "Now an action."}
        t.write(creature, "creatureState")
        migration(t, "0.1.0", "0.2.0", name="creatureState")
        rg.retire(t.root, "creatureState.health", "0.2.0")
        self.assertRefused(t, "creatureState.health")

    def test_new_registries_in_format_2(self):
        t = self.upgraded()
        other = copy.deepcopy(MINI)
        other["registry"], other["typeName"] = "gadgets", "Gadget"
        other["fields"]["rows"]["of"]["typeName"] = "GadgetRow"
        for version, stability, ok in (("1.0.0", "stable", True), ("0.1.0", "experimental", True),
                                       ("0.1.0", "stable", False), ("1.0.0", "experimental", False)):
            with self.subTest(version=version, stability=stability):
                s = copy.deepcopy(other)
                s["version"], s["stability"] = version, stability
                if stability == "stable":
                    s.pop("experimentalId")
                t.write(s, "gadgets")
                r = t.refusals()
                self.assertEqual(not any("gadgets" in e for e in r), ok, r)


# ---------------------------------------------------------------- Kiln's own declared registries

class Declared(Base):
    def test_native_declared_reader_distinguishes_null_ops_from_absent(self):
        d = copy.deepcopy(DECLARED)
        fields = d["fields"]
        fields["parts"]["readOnly"] = True
        fields["items"]["readOnly"] = True
        for row in (fields["items"], fields["parts"]["fields"]["n"]):
            row.pop("ops")
        t = self.tree(declared=d)
        rg.update_lock(t.root)
        for row in (fields["items"], fields["parts"]["fields"]["n"]):
            row["ops"] = None
            t.declare(d)
            with self.subTest(kind=row["type"]):
                self.assertRefused(t, "ops")
                with self.assertRaisesRegex(rg.LockError, "ops"):
                    rg._freeze().baseline_from_dir(t.root)
            row["ops"] = "none"
            t.declare(d)
            self.assertEqual(t.errs(), [])

    def test_declared_numbers_must_survive_native_json_parsing(self):
        d = copy.deepcopy(DECLARED)
        d["fields"]["speed"].pop("default")
        d["fields"]["items"]["of"] = {"type": "float", "min": 0, "max": 1e308}
        t = self.tree(declared=d)
        rg.update_lock(t.root)
        for value in (float("nan"), float("inf"), 10**400):
            for field in ("speed", "items"):
                with self.subTest(value=value, field=field):
                    changed = copy.deepcopy(d)
                    spec = changed["fields"][field]
                    spec.get("of", spec)["max"] = value
                    t.declare(changed)
                    self.assertRefused(t, "finite")
                    with self.assertRaisesRegex(rg.LockError, "finite"):
                        rg._freeze().baseline_from_dir(t.root)

    def test_loader_limits_and_metadata_for_kiln_declarations(self):
        d = copy.deepcopy(DECLARED)
        d["doc"] = "é" * 2048
        d["fields"]["mode"]["values"] = ["a" * 64]
        m = self.tree(declared=d).model()
        self.assertEqual(m.errors, [])
        self.assertEqual(m.warnings, [])
        for case, change in {
            "empty": lambda x: x.update(doc=""),
            "game name": lambda x: x.update(doc="keen::Example"),
            "offset": lambda x: x.update(doc="offset +0X6"),
            "field doc": lambda x: x["fields"]["speed"].update(doc=False),
            "timing": lambda x: x["fields"]["parts"].update(joinedClient="bogus"),
            "long enum": lambda x: x["fields"]["mode"].update(values=["a" * 65]),
            "newline": lambda x: x["fields"]["mode"].update(values=["a\n"]),
        }.items():
            with self.subTest(case=case):
                self.assertTrue(self.tree(declared=bump(d, "0.1.1", change)).model().errors)

    def test_declared_soft_limits_warn_instead_of_refusing(self):
        # doc > 4096 UTF-8 bytes warns and succeeds; game words in a long doc still refuse
        d = copy.deepcopy(DECLARED)
        d["doc"] = "é" * 2048 + "x"
        m = self.tree(declared=d).model()
        self.assertEqual(m.errors, [])
        self.assertTrue(any("4096" in w for w in m.warnings), m.warnings)
        bad_doc = copy.deepcopy(d)
        bad_doc["doc"] = ("a" * 4100) + " keen::Example"
        self.assertTrue(self.tree(declared=bad_doc).model().errors)

        # > 512 fields warns and succeeds (bounded by 1 MiB schema limit)
        many = copy.deepcopy(DECLARED)
        many["fields"].update({f"f{i}": DECLARED["fields"]["speed"] for i in range(509)})
        m_fields = self.tree(declared=many).model()
        self.assertEqual(m_fields.errors, [])
        self.assertTrue(any("512" in w for w in m_fields.warnings), m_fields.warnings)

        # maxItems > 4096 warns and succeeds, while single list literals stay capped at 4096 and fixedLength > 4096 refuses
        wide = copy.deepcopy(DECLARED)
        wide["fields"]["items"]["maxItems"] = 8192
        m_items = self.tree(declared=wide).model()
        self.assertEqual(m_items.errors, [])
        self.assertTrue(any("4096" in w and "maxItems" in w for w in m_items.warnings), m_items.warnings)
        over_default = copy.deepcopy(wide)
        over_default["fields"]["items"]["default"] = ["game:a"] * 4097
        self.assertTrue(self.tree(declared=over_default).model().errors)

    def test_declaration_size_and_depth_are_loader_limits(self):
        d = copy.deepcopy(DECLARED)
        for _ in range(14):
            d["fields"] = {"group": {"type": "struct", "fields": d["fields"]}}
        # A scalar under 14 struct wrappers is at level 31. The original parts.n is at 33.
        self.assertTrue(any("levels" in e for e in self.tree(declared=d).model().errors))
        d["fields"] = d["fields"]["group"]["fields"]
        self.assertEqual(self.tree(declared=d).model().errors, [])
        d["ids"]["rule"] = "a" * (1 << 20)
        self.assertTrue(any("1 MiB" in e for e in self.tree(declared=d).model().errors))

    def test_declared_value_limit_counts_defaults_after_entry_overrides(self):
        d = copy.deepcopy(DECLARED)
        d["fields"]["speed"].pop("default")
        d["fields"]["items"].update(maxItems=4096, default=["game:a"] * 4096)
        d["entries"] = {f"a:{i}": {} for i in range(256)}
        self.assertTrue(any("values" in e for e in self.tree(declared=d).model().errors))
        d["entries"]["a:1"]["items"] = []  # replaces the default list in just that entry
        self.assertEqual(self.tree(declared=d).model().errors, [])

    def test_list_elements_match_native_value_of(self):
        d = copy.deepcopy(DECLARED)
        items = d["fields"]["items"]
        items["of"]["optional"] = True
        items["default"] = [None]  # optional is on FieldSpec, never the list's scalar element
        self.assertTrue(self.tree(declared=d).model().errors)
        items.update(of={"type": "struct", "fields": {"parts": d["fields"]["parts"]}},
                     default=[{"parts": {"n": 2}}, {"parts.n": 3}])
        self.assertEqual(self.tree(declared=d).model().errors, [])
        items["default"][0]["parts.n"] = 3
        self.assertTrue(self.tree(declared=d).model().errors)

    def test_declared_lengths_use_effective_defaults_and_entry_values(self):
        d = copy.deepcopy(DECLARED)
        d["fields"]["parts"]["fields"]["n"].update(readOnly=True, ops="none", default=1)
        d["fields"]["items"].update(ops="indexed", lengthField="parts.n", lengthOffset=1,
                                    default=["game:a", "game:b"])
        d["entries"] = {"kiln:example": {"parts.n": 0, "items": ["game:a"]}}
        self.assertEqual(self.tree(declared=d).model().errors, [])
        for change in (lambda x: x["fields"]["items"].update(default=["game:a"]),
                       lambda x: x["entries"].update({"kiln:two": {"parts": {"n": 2}}}),
                       lambda x: x["entries"].update({"kiln:two": {"items": []}})):
            with self.subTest(change=change):
                bad = bump(d, "0.1.1", change)
                self.assertTrue(any("lengthField" in e for e in self.tree(declared=bad).model().errors))
        del d["fields"]["parts"]["fields"]["n"]["default"]
        self.assertEqual(self.tree(declared=d).model().errors, [])  # an entry can supply the length
        d["entries"]["kiln:two"] = {}
        self.assertTrue(self.tree(declared=d).model().errors)

    def test_declared_references_must_resolve_in_kilns_schemas(self):
        for target in ("missingGameRegistry", "kiln:missingDeclaration", "kiln::wrong", "Invalid:demo",
                       "x" * 65 + ":demo", "game:demo", "kiln.api:demo", "permissions:demo",
                       "templates", "inputCategories"):
            with self.subTest(target=target):
                d = copy.deepcopy(DECLARED)
                d["fields"]["items"]["of"]["registry"] = target
                self.assertTrue(any(target in e for e in self.tree(declared=d).model().errors))
        for target in ("kiln:demo", "busy-hands:workshops", "things"):
            with self.subTest(target=target):
                d["fields"]["items"]["of"]["registry"] = target
                self.assertEqual(self.tree(declared=d).model().errors, [])

    def test_a_declared_list_keeps_its_managed_unit(self):
        d = copy.deepcopy(DECLARED)
        d["fields"]["items"].update(unit="metres", of={"type": "float", "min": 0, "max": 50})
        t = self.frozen(declared=d)
        t.declare(bump(stable(d), "1.0.1", lambda s: s["fields"]["items"].update(unit="feet")))
        self.assertRefused(t, "unit")

    def test_invalid_declared_records_cannot_pass_as_additions(self):
        for path, values in (("speed", {"default": True}), ("speed", {"default": 11}), ("items", {"unit": 1}),
                             ("speed", {"optional": True}), ("speed", {"typeName": "bad"}),
                             ("mode", {"default": "gone"}), ("items", {"maxItems": 0}),
                             ("items", {"ops": "indexed", "fixedLength": 4097}),
                             ("items", {"ops": "indexed"}), ("items", {"lengthOffset": 1}),
                             ("items", {"ops": "indexed", "lengthField": "speed"}),
                             ("items", {"of": {"type": "flags", "values": ["x"]}})):
            with self.subTest(path=path, values=values):
                d = copy.deepcopy(DECLARED)
                d["fields"][path].update(values)
                self.assertTrue(self.tree(declared=d).model().errors)
        for bad in ({"entries": {"Kiln:Bad": {}}}, {"entries": {"kiln:one": 5}},
                    {"traits": {"Bad": "a trait"}}, {"registrySchema": True}):
            with self.subTest(bad=bad):
                self.assertTrue(self.tree(declared={**DECLARED, **bad}).model().errors)

    def test_declared_enum_type_name_and_null_default_are_contracts(self):
        d = copy.deepcopy(DECLARED)
        d["fields"]["mode"]["typeName"] = "DemoMode"
        d["fields"]["target"] = {"type": "ref", "registry": "things", "optional": True,
                                "default": None, "ops": "set", "joinedClient": "now"}
        t = self.frozen(declared=d)
        for change in (lambda fs: fs["mode"].update(typeName="OtherMode"), lambda fs: fs["target"].pop("default")):
            changed = stable(d, "1.0.1")
            change(changed["fields"])
            t.declare(changed)
            self.assertRefused(t, "breaking change")

    def test_declared_entry_values_use_the_field_contract(self):
        d = copy.deepcopy(DECLARED)
        d["traits"] = {"fast": "Fast things."}
        values = {"speed": 3, "parts": {"n": 2}, "_traits": ["fast"], "items": ["game:x"]}
        d["entries"] = {"kiln:one": values}
        self.assertEqual(self.tree(declared=d).model().errors, [])
        for bad in ({"speed": 12}, {"parts.n": False}, {"parts": {"oops": 1}},
                    {"_traits": ["unknown"]}, {"items": [1]}, {"unknown": 2}):
            with self.subTest(change=bad):
                d["entries"]["kiln:one"] = bad
                self.assertTrue(self.tree(declared=d).model().errors)

    def test_declaration_names_and_implicit_entry_add(self):
        s = copy.deepcopy(DECLARED)
        s.pop("entry")  # declared.cpp defaults add to true
        s["entries"] = {"kiln:one": {}, "kiln:two": {}}
        s["fields"]["parts"]["typeName"] = "DemoPart"
        t = self.frozen(declared=s)
        for key, change in (("entry.add", lambda x: x.update(entry={"add": False})),
                            ("kiln:one", lambda x: x["entries"].pop("kiln:one")),
                            ("DemoPart", lambda x: x["fields"]["parts"].update(typeName="OtherPart"))):
            with self.subTest(key=key):
                t.declare(bump(stable(s), "1.0.1", change))
                self.assertRefused(t, key)

    def test_declared_operations_must_be_loadable(self):
        for bad in ({"raw": "allowed"}, {"entry": {"remove": "disabled"}}, {"backend": "other"},
                    {"editsPerCall": 1}):
            with self.subTest(bad=bad):
                self.assertTrue(self.tree(declared={**DECLARED, **bad}).model().errors)

    def test_they_are_validated(self):
        def bad(change, needle):
            d = copy.deepcopy(DECLARED)
            change(d)
            t = self.tree(declared=d)
            errs = rg.load(t.root).errors
            self.assertTrue(any(needle in e for e in errs), f"{needle!r} not in {errs}")
        bad(lambda d: d.update(declaredBy="someone"), "declaredBy")
        bad(lambda d: d.update(version="1.0"), "version")
        bad(lambda d: d.pop("experimentalId"), "experimentalId")
        bad(lambda d: d.update(colour="red"), "unknown key")
        bad(lambda d: d["fields"]["speed"].pop("joinedClient"), "joinedClient")
        bad(lambda d: d["fields"]["speed"].pop("max"), "min and max")
        bad(lambda d: d["fields"]["mode"].update(ops="number"), "ops")
        bad(lambda d: d["fields"]["speed"].update(type="decimal"), "type")
        t = self.tree(declared=DECLARED)
        (t.root / "schema" / "registry" / "kiln" / "other.json").write_text(json.dumps(DECLARED))  # kiln:demo in other.json
        self.assertTrue(any("other.json" in e for e in rg.load(t.root).errors))

    def test_they_stay_out_of_generation(self):
        t = self.tree(declared=DECLARED)
        rg.update_lock(t.root)
        m = t.model()
        self.assertEqual(m.errors, [])
        self.assertEqual(list(m.registries), ["things"])
        self.assertEqual(list(m.declared), ["kiln:demo"])
        out = rg.render(m, rg.read_lock(t.root))
        self.assertFalse([k for k, v in out.items() if "kiln:demo" in v or "KilnDemo" in v])
        rg.update_lock(t.root, fmt=2)
        self.assertEqual(rg.render(t.model(), rg.read_lock(t.root)), out)
        self.assertEqual(list(t.lock()["registries"]), ["things"])

    def test_their_lock_rules(self):
        t = self.tree(declared=DECLARED)
        rg.update_lock(t.root)
        rg.update_lock(t.root, fmt=2)
        t.declare(bump(DECLARED, "0.1.1", lambda d: d["fields"].__setitem__(
            "size", {"type": "int", "min": 0, "max": 9, "ops": "number", "joinedClient": "serverOnly"})))
        self.assertTrue(any("kiln:demo.size" in e for e in t.errs()), t.errs())
        self.assertAccepted(t)
        t.declare(bump(DECLARED, "0.1.2", lambda d: d["fields"]["speed"].__setitem__("max", 5)))
        self.assertRefused(t, "0.2.0")
        t.declare(bump(DECLARED, "0.1.2"))
        self.assertRefused(t, "kiln:demo.size")                       # dropped without being retired
        rg.retire(t.root, "kiln:demo.size", "0.2.0")
        t.declare(bump(DECLARED, "0.2.0", lambda d: d["fields"]["speed"].__setitem__("max", 5)))
        self.assertAccepted(t)                                         # no migration file for a declared registry
        self.assertEqual(t.lock()["declared"]["kiln:demo"]["retired"]["size"]["retiredIn"], "0.2.0")
        t.declare(bump(DECLARED, "0.2.1", lambda d: d["fields"]["speed"].__setitem__("max", 5) or d["fields"].__setitem__(
            "size", {"type": "int", "min": 0, "max": 9, "ops": "number", "joinedClient": "serverOnly"})))
        self.assertRefused(t, "never reused")

    def test_a_stable_declared_registry(self):
        t = self.frozen(declared=DECLARED)
        demo = t.lock()["declared"]["kiln:demo"]
        self.assertEqual((demo["stability"], demo["frozen"], demo["history"][-1]),
                         ("stable", "1.0.0", {"version": "1.0.0", "freeze": True}))
        t.declare(bump(stable(DECLARED), "1.1.0", lambda d: d["fields"]["speed"].__setitem__("max", 20)))
        self.assertAccepted(t)
        for name, change in {"default": lambda d: d["fields"]["speed"].__setitem__("default", 2),
                             "narrower": lambda d: d["fields"]["speed"].__setitem__("max", 5),
                             "ref": lambda d: d["fields"]["items"]["of"].__setitem__("registry", "kiln:demo"),
                             "gone": lambda d: d["fields"].pop("mode")}.items():
            with self.subTest(change=name):
                t.declare(bump(stable(DECLARED), "1.2.0", lambda d: d["fields"]["speed"].__setitem__("max", 20) or change(d)))
                self.assertRefused(t, "stable", name)
        t.declare(bump(stable(DECLARED), "2.0.0", lambda d: d["fields"]["speed"].__setitem__("max", 20)))
        self.assertRefused(t, "stable")
        t.declare(bump(DECLARED, "1.2.0"))
        self.assertRefused(t, "stays stable")


class Migrations(Base):
    def test_migrations_must_be_usable_by_the_field_renamer(self):
        for fmt in (1, 2):
            t = self.tree()
            rg.update_lock(t.root)
            rg.update_lock(t.root, fmt=fmt)
            s = bump(MINI, "0.2.0")
            s["fields"]["height"] = s["fields"].pop("size")
            leaves = s["fields"]["rows"]["of"]["fields"]
            leaves["count"] = leaves.pop("n")
            t.write(s)
            for source in ("size", "rows[].n"):
                rg.retire(t.root, "things." + source, "0.2.0")
            def rename(fields):
                migration(t, "0.1.0", "0.2.0", fields=fields)
            # The running schema wins over a rename. An indexed edit needs a leaf on both sides.
            for bad in ({"fixed": "height"}, {"rows[].n": "height"}, {"size": "rows[].count"}):
                with self.subTest(fmt=fmt, fields=bad):
                    rename(bad)
                    self.assertRefused(t, "things-0.1.0-0.2.0.json")
            rename({"size": "height", "rows[].n": "rows[].count"})
            self.assertAccepted(t)
            rg._freeze().baseline_from_dir(t.root)
            for bad in ({"fields": {"rows[].n": "height"}}, {"ids": {"game:start": "game:end\n"}}):
                with self.subTest(fmt=fmt, migration=bad):
                    migration(t, "0.1.0", "0.2.0", **bad)
                    self.assertRefused(t, "things-0.1.0-0.2.0.json")
                    with self.assertRaisesRegex(rg.LockError, "things-0.1.0-0.2.0.json"):
                        rg._freeze().baseline_from_dir(t.root)

    def test_migrations_are_never_schemas(self):
        t = self.tree(declared=DECLARED)
        mig = t.root / "schema" / "registry" / "migrations"
        mig.mkdir()
        (mig / "things-0.1.0-0.2.0.json").write_text(json.dumps({"registry": "things", "from": "0.1.0", "to": "0.2.0",
                                                                "ids": {}, "fields": {}}))
        (mig / "gadgets.json").write_text(json.dumps(dict(MINI, registry="gadgets")))
        (t.root / "schema" / "registry" / "kiln" / "migrations").mkdir()
        (t.root / "schema" / "registry" / "kiln" / "migrations" / "demo.json").write_text(json.dumps(DECLARED))
        m = t.model()
        self.assertEqual(m.errors, [])
        self.assertEqual((list(m.registries), list(m.declared)), (["things"], ["kiln:demo"]))


# ---------------------------------------------------------------- hand-edited locks

class Integrity(Base):
    def test_migration_names_belong_to_the_versions_of_the_step(self):
        t = self.tree()
        rg.update_lock(t.root)
        rg.update_lock(t.root, fmt=2)
        s = copy.deepcopy(MINI)
        for before, after, src, dst in (("0.1.0", "0.2.0", "size", "height"),
                                        ("0.2.0", "0.3.0", "height", "length")):
            s["version"] = after
            s["fields"][dst] = s["fields"].pop(src)
            t.write(s)
            rg.retire(t.root, f"things.{src}", after)
            migration(t, before, after, fields={src: dst})
            self.assertAccepted(t)
        t.write(stable(s))
        self.assertAccepted(t)  # the first destination was itself retired by the second step
        for src, dst in (("length", "height"), ("size", "length"), ("size", "size")):
            with self.subTest(src=src, dst=dst):
                migration(t, "0.1.0", "0.2.0", fields={src: dst})
                self.assertRefused(t, "things-0.1.0-0.2.0.json")

    def test_a_pending_retirement_cannot_skip_its_breaking_step(self):
        t = self.tree(declared=DECLARED)
        rg.update_lock(t.root)
        rg.update_lock(t.root, fmt=2)
        rg.retire(t.root, "things.size", "0.2.0")
        rg.retire(t.root, "kiln:demo.speed", "0.2.0")
        t.write(bump(MINI, "0.1.0", lambda x: x["fields"].pop("size")))
        t.declare(bump(DECLARED, "0.1.0", lambda x: x["fields"].pop("speed")))
        for name in ("things.size", "kiln:demo.speed"):
            self.assertTrue(any(name in e and "0.2.0" in e for e in t.refusals()), t.refusals())
        t.write(bump(stable(MINI), "1.0.0", lambda x: x["fields"].pop("size")))
        t.declare(bump(stable(DECLARED), "1.0.0", lambda x: x["fields"].pop("speed")))
        self.assertRefused(t, "0.2.0")

    def edited(self, edit):
        t = self.frozen()
        lock = t.lock()
        edit(lock)
        t.put_lock(lock)
        return t

    def test_hand_edits_are_refused(self):
        cases = {
            "field id exceeds its 16 bits": lambda k: k["registries"]["things"]["fields"]["color"].update(id=65537),
            "registry id exceeds its 16 bits": lambda k: k["registries"]["things"].update(id=65537),
            "launcher kind disagrees": lambda k: k["registries"]["things"].update(kind="instance"),
            "duplicate field id": lambda k: k["registries"]["things"]["fields"]["color"].__setitem__("id", 1),
            "history not ending at the version": lambda k: k["registries"]["things"]["history"].pop(),
            "history out of order": lambda k: k["registries"]["things"]["history"].reverse(),
            "a breaking step after the freeze": lambda k: k["registries"]["things"]["history"].append(
                {"version": "2.0.0", "breaking": True}) or k["registries"]["things"].__setitem__("version", "2.0.0"),
            "freeze on a step inside 0.x": lambda k: k["registries"]["things"]["history"].__setitem__(
                0, {"version": "0.1.0", "freeze": True}),
            "frozen but experimental": lambda k: k["registries"]["things"].__setitem__("stability", "experimental"),
            "a declared id": lambda k: k.setdefault("declared", {}).__setitem__("kiln:x", {"id": 99}),
            "unknown history key": lambda k: k["registries"]["things"]["history"][0].__setitem__("migrated", True),
        }
        for name, edit in cases.items():
            with self.subTest(edit=name):
                t = self.edited(edit)
                self.assertTrue(t.refusals(), name)


# ---------------------------------------------------------------- the published baseline

class Baseline(Base):
    def test_export_checks_a_functions_explicit_id_against_the_lock(self):
        from test_function_kind import SAMPLE
        t = self.tree()
        schema = copy.deepcopy(SAMPLE)
        t.write(schema, "gameFunctions")
        for fmt in (1, 2):
            with self.subTest(fmt=fmt):
                lock = rg.update_lock(t.root, fmt=fmt)
                row = t.model().registries["gameFunctions"].rows[0]
                entry = schema["entries"][0]
                entry["stableId"] = rg.field_id(lock, row)
                t.write(schema, "gameFunctions")
                rg._freeze().baseline_from_dir(t.root)
                entry["stableId"] += 1
                t.write(schema, "gameFunctions")
                self.assertTrue(any("stableId" in e for e in t.refusals()))
                try:
                    with self.assertRaisesRegex(rg.LockError, "stableId"):
                        rg._freeze().baseline_from_dir(t.root)
                finally:
                    entry["stableId"] -= 1
                    t.write(schema, "gameFunctions")

    def test_implicit_and_explicit_zero_offsets_allow_list_growth(self):
        schema = copy.deepcopy(DECLARED)
        schema["fields"]["parts"]["fields"]["n"].update(readOnly=True, ops="none")
        schema["fields"]["items"].update(ops="indexed", lengthField="parts.n")
        t = self.frozen(declared=schema)
        for version, explicit in (("1.1.0", True), ("1.2.0", False)):
            with self.subTest(version=version):
                base = t.snapshot()
                self.addCleanup(shutil.rmtree, base, True)
                items = schema["fields"]["items"]
                items["maxItems"] += 1
                if explicit:
                    items["lengthOffset"] = 0
                else:
                    items.pop("lengthOffset", None)
                t.declare(stable(schema, version))
                self.assertAccepted(t)
                self.assertEqual(self.compare(t, base), [])
        items["lengthOffset"] = 1
        t.declare(stable(schema, "1.3.0"))
        self.assertRefused(t, "lengthOffset")

    def test_export_runs_the_same_registry_validators(self):
        from test_function_kind import SAMPLE
        t = self.tree(instance=CREATURE)
        t.write(SAMPLE, "gameFunctions")
        rg.update_lock(t.root)
        for fmt in (1, 2):
            rg.update_lock(t.root, fmt=fmt)
            rg._freeze().baseline_from_dir(t.root)
            for schema, change in ((SAMPLE, lambda d: d.pop("doc")),
                                   (CREATURE, lambda d: d["fields"]["health"].update(state="invalid"))):
                with self.subTest(fmt=fmt, kind=schema["kind"]):
                    bad = copy.deepcopy(schema)
                    change(bad)
                    t.write(bad, schema["registry"])
                    try:
                        self.assertTrue(t.model().errors)
                        with self.assertRaisesRegex(rg.LockError, schema["registry"]):
                            rg._freeze().baseline_from_dir(t.root)
                    finally:
                        t.write(schema, schema["registry"])

    def test_declared_lock_is_readable_by_the_next_release(self):
        t = self.frozen(declared=DECLARED)
        lock = t.lock()
        lock["declared"]["kiln:demo"]["fields"]["mode"]["since"] = "0.0.1"
        t.put_lock(lock)
        self.assertTrue(any("kiln:demo.mode" in e for e in t.errs()))
        self.assertAccepted(t)
        rg._freeze().baseline_from_dir(t.root)

    def test_an_older_declared_minor_cannot_turn_a_patch_into_a_break(self):
        t, base = self.published()
        narrowed = bump(DECLARED, "0.1.1", lambda d: d["fields"]["speed"].update(max=8))
        t.declare(narrowed)
        rg.update_lock(t.root, fmt=2)
        t.declare(stable(narrowed))
        lock = rg.update_lock(t.root)
        # A rewritten history crosses a minor, but both the published and converted
        # declarations were on 0.1.x. No breaking step followed the published schema.
        d = lock["declared"]["kiln:demo"]
        d["since"] = "0.0.1"
        d["history"][0]["breaking"] = True
        d["history"].insert(0, {"version": d["since"]})
        t.put_lock(lock)
        self.assertEqual(t.errs(), [])
        self.assertTrue(any("kiln:demo.speed" in e for e in self.compare(t, base)))

    def test_removing_a_list_maximum_widens_the_contract(self):
        t, base = self.published()
        rg.update_lock(t.root, fmt=2)
        t.write(bump(stable(MINI), "1.0.0", lambda d: d["fields"]["tags"].pop("maxItems")))
        t.declare(bump(stable(DECLARED), "1.0.0", lambda d: d["fields"]["items"].pop("maxItems")))
        self.assertAccepted(t)
        self.assertEqual(self.compare(t, base), [])
        t.write(stable(MINI, "1.0.1"))
        t.declare(stable(DECLARED, "1.0.1"))
        for name in ("things.tags", "kiln:demo.items"):
            self.assertRefused(t, name)

    def test_a_later_minor_cannot_excuse_a_declared_retirement_in_a_patch(self):
        t, base = self.published()
        rg.update_lock(t.root, fmt=2)
        t.declare(bump(DECLARED, "0.2.0", lambda d: d["fields"].pop("speed")))
        rg.retire(t.root, "kiln:demo.speed", "0.2.0")
        lock = rg.update_lock(t.root)
        self.assertEqual(self.compare(t, base), [])
        d = lock["declared"]["kiln:demo"]
        d["since"] = "0.0.1"
        d["history"][:1] = [{"version": d["since"]}, {"version": "0.1.1", "breaking": True}]
        d["retired"]["speed"]["retiredIn"] = "0.1.1"
        t.put_lock(lock)
        self.assertEqual(t.errs(), [])
        self.assertTrue(any("retiredIn" in e for e in self.compare(t, base)))

    def test_a_current_lock_must_be_readable_by_the_next_release(self):
        s = copy.deepcopy(MINI)
        s["entry"]["texts"] = ["name", "description"]
        t = self.frozen(schema=s)
        reordered = stable(s)
        reordered["entry"]["texts"].reverse()
        reordered["fields"]["size"]["csName"] = "Size"
        t.write(reordered)
        self.assertEqual(t.refusals(), [])  # no change of contract, no version bump
        self.assertTrue(any("refresh the contract" in e for e in t.errs()))
        self.assertAccepted(t)
        rg._freeze().baseline_from_dir(t.root)

    def test_format_2_records_cannot_override_format_1_schemas(self):
        t, _ = self.published(schema=stable(MINI, "0.1.0"))
        original = t.lock()
        for part in ("declared", "stability"):
            with self.subTest(part=part):
                mixed = copy.deepcopy(original)
                if part == "declared":
                    mixed["declared"] = {"kiln:demo": {"fields": {}}}
                else:
                    mixed["registries"]["things"]["stability"] = "experimental"
                t.put_lock(mixed)
                with self.assertRaises(rg.LockError):
                    rg._freeze().baseline_from_dir(t.root)
                self.assertTrue(t.refusals())

    def test_an_incomplete_legacy_schema_is_no_baseline(self):
        _, root = self.published()
        path = root / rg.SCHEMA_DIR / "things.json"
        d = json.loads(path.read_text())
        del d["entry"]
        path.write_text(json.dumps(d))
        with self.assertRaises(rg.LockError):
            rg._freeze().baseline_from_dir(root)

    def test_a_registry_of_texts_alone_is_a_baseline(self):
        # 33.30's lore: no field, only the titles and texts of the game's own entries
        notes = bump(MINI, "0.1.0", lambda d: d.update(registry="notes", typeName="Note", fields={}, raw="refused",
                                                       entry={"add": False, "remove": False, "texts": ["name", "description"]}))
        t = self.tree()
        t.write(notes, "notes")
        rg.update_lock(t.root)
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        self.assertEqual(self.compare(t, base), [])
        # and a lock that lost the fields its schema has is still none
        path = base / "schema" / "registry" / "ids.lock.json"
        lock = json.loads(path.read_text())
        lock["registries"]["things"]["fields"] = {}
        path.write_text(json.dumps(lock))
        with self.assertRaises(rg.LockError):
            self.compare(t, base)

    def test_new_alias_needs_a_real_publication_version(self):
        t = self.frozen()
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        for since in ("not-a-version", "1.0.0"):
            with self.subTest(since=since):
                s = stable(MINI, "1.0.1")
                s["aliases"] = {"height": {"of": "size", "doc": "Same value.", "since": since}}
                t.write(s)
                errors = t.refusals() + self.compare(t, base)
                self.assertTrue(any("since" in e for e in errors), errors)

    def test_new_fields_and_retirements_cannot_be_backdated_to_the_previous_release(self):
        t, _ = self.published()
        rg.update_lock(t.root, fmt=2)
        for ver, prev in (("0.2.0", "0.1.0"), ("0.3.0", "0.2.0")):
            t.write(bump(MINI, ver))
            t.declare(bump(DECLARED, ver))
            migration(t, prev, ver)
            rg.update_lock(t.root)
            if ver == "0.2.0":
                base = t.snapshot()
                self.addCleanup(shutil.rmtree, base, True)
        rg.retire(t.root, "things.size", "0.3.0")
        rg.retire(t.root, "kiln:demo.speed", "0.3.0")
        t.write(bump(MINI, "0.3.0", lambda s: s["fields"].pop("size")))
        t.declare(bump(DECLARED, "0.3.0", lambda d: d["fields"].pop("speed")))
        s = bump(MINI, "0.3.1", lambda x: x["fields"].pop("size"))
        s["fields"]["weight"] = copy.deepcopy(MINI["fields"]["size"])
        t.write(s)
        lock = rg.update_lock(t.root)
        self.assertEqual(self.compare(t, base), [])
        lr = lock["registries"]["things"]
        lr["fields"]["weight"]["since"] = "0.2.0"
        lr["retired"]["size"]["retiredIn"] = "0.2.0"
        lock["declared"]["kiln:demo"]["retired"]["speed"]["retiredIn"] = "0.2.0"
        t.put_lock(lock)
        errors = self.compare(t, base)
        for name in ("things.size", "things.weight", "kiln:demo.speed"):
            self.assertTrue(any(name in e for e in errors), errors)

    def test_an_incomplete_format_2_contract_is_no_baseline(self):
        t = self.frozen(instance=CREATURE, declared=DECLARED)
        original = t.lock()
        for drop in (lambda k: k["declared"]["kiln:demo"]["fields"].pop("speed"),
                     lambda k: k["declared"]["kiln:demo"].update(version="1.0.1"),
                     lambda k: k["registries"]["creatureState"]["actions"].pop("heal"),
                     lambda k: k["registries"]["things"]["contract"].pop("entry"),
                     lambda k: k["registries"]["things"]["fields"]["size"].pop("max")):
            lock = copy.deepcopy(original)
            drop(lock)
            t.put_lock(lock)
            with self.subTest(change=drop), self.assertRaises(rg.LockError):
                rg._freeze().baseline_from_dir(t.root)

    def test_a_legacy_declared_minor_step_survives_conversion(self):
        t, base = self.published()
        narrowed = bump(DECLARED, "0.2.0", lambda d: d["fields"]["speed"].update(max=8))
        t.declare(narrowed)
        self.assertEqual(self.compare(t, base), [])
        rg.update_lock(t.root, fmt=2)
        self.assertEqual(self.compare(t, base), [])
        t.declare(stable(narrowed))
        self.assertAccepted(t)
        self.assertEqual(self.compare(t, base), [])

    def test_legacy_stable_freeze_cannot_move_to_an_earlier_history_entry_or_1x(self):
        t = self.tree(schema=stable(MINI, "0.1.0"))
        rg.update_lock(t.root)
        t.write(stable(MINI, "0.1.1"))
        rg.update_lock(t.root)
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        rg.update_lock(t.root, fmt=2)
        t.write(stable(MINI))
        lock = rg.update_lock(t.root)
        self.assertEqual(self.compare(t, base), [])
        for ver in ("0.1.0", "1.0.0"):
            lock["registries"]["things"]["frozen"] = ver
            t.put_lock(lock)
            self.assertTrue(any("frozen" in e for e in self.compare(t, base)))

    def test_rewritten_lock_cannot_backdate_a_freeze(self):
        t, base = self.published()
        rg.update_lock(t.root, fmt=2)
        t.write(stable(MINI))
        t.declare(stable(DECLARED))
        lock = rg.update_lock(t.root)
        lock["registries"]["things"]["frozen"] = "0.1.0"
        lock["declared"]["kiln:demo"].update(frozen="1.0.0", since="1.0.0", history=[{"version": "1.0.0"}])
        t.put_lock(lock)
        errors = self.compare(t, base)
        for name in ("things", "kiln:demo"):
            self.assertTrue(any(name in e and "freeze" in e for e in errors), errors)

    def test_a_rewritten_lock_cannot_drop_a_published_action_or_alias(self):
        s = copy.deepcopy(MINI)
        s["aliases"] = {"bits": {"of": "parts", "doc": "Alias", "since": "0.1.0"}}
        t = self.frozen(schema=s, instance=CREATURE)
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        lock = t.lock()
        t.write(stable(MINI))
        t.write(bump(stable(CREATURE), "1.0.0", lambda x: x["actions"].pop("heal")), "creatureState")
        lock["registries"]["creatureState"]["actions"].pop("heal")
        lock["registries"]["things"]["contract"].update(aliases={})
        lock["registries"]["things"]["contract"].pop("aliasSince")
        t.put_lock(lock)
        self.assertEqual(t.errs(), [])
        errors = self.compare(t, base)
        for needle in ("action heal gone", "alias bits gone"):
            self.assertTrue(any(needle in e for e in errors), errors)

    def test_no_whole_registry_retirement_even_in_the_first_freeze(self):
        t, base = self.published()
        lock = rg.update_lock(t.root, fmt=2)
        gone = lock["registries"].pop("creatureState")
        lock["retiredRegistries"]["creatureState"] = {"id": gone["id"]}
        t.put_lock(lock)
        (t.root / rg.SCHEMA_DIR / "creatureState.json").unlink()
        self.assertTrue(any("creatureState" in e for e in self.compare(t, base)))

    def test_a_published_migration_cannot_be_redirected(self):
        t, _ = self.published()
        t.write(bump(MINI, "0.2.0"))
        migration(t, "0.1.0", "0.2.0", ids={"game:a": "game:b"})
        rg.update_lock(t.root)
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        migration(t, "0.1.0", "0.2.0", ids={"game:a": "game:c"})
        self.assertEqual(t.errs(), [])
        self.assertTrue(any("migration" in e for e in self.compare(t, base)))

    def test_an_incomplete_baseline_is_no_baseline(self):
        t, base = self.published()
        fz = rg._freeze()
        (base / rg.SCHEMA_DIR / "creatureState.json").unlink()
        with self.assertRaises(rg.LockError):
            fz.baseline_from_dir(base)
        with self.assertRaises(rg.LockError):
            fz.baseline_from_files("empty", {rg.LOCK: "{}"})
        rg.update_lock(t.root, fmt=2)
        (t.root / fz.DECLARED_DIR / "demo.json").unlink()
        with self.assertRaises(rg.LockError):
            fz.baseline_from_dir(t.root)

    def test_rewritten_stable_history_and_unversioned_addition(self):
        t = self.frozen(declared=DECLARED)
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        lock = t.lock()
        lock["registries"]["things"]["frozen"] = "0.1.0"
        lock["declared"]["kiln:demo"]["frozen"] = "0.1.0"
        newer = stable(MINI)
        newer["fields"]["weight"] = copy.deepcopy(MINI["fields"]["size"])
        t.write(newer)
        lock["registries"]["things"]["fields"]["weight"] = dict(
            lock["registries"]["things"]["fields"]["size"], id=99, since="1.0.0")
        t.put_lock(lock)
        errors = self.compare(t, base)
        for needle in ("things: frozen", "kiln:demo: frozen", "version bump"):
            self.assertTrue(any(needle in e for e in errors), errors)

    def published(self, **kw):
        t = self.tree(instance=CREATURE, declared=DECLARED, **kw)
        rg.update_lock(t.root)
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        return t, base

    def compare(self, t, base):
        fz = rg._freeze()
        return fz.baseline_errors(t.model(), rg.read_lock(t.root), fz.baseline_from_dir(base))

    def test_an_unchanged_tree_matches(self):
        t, base = self.published()
        self.assertEqual(self.compare(t, base), [])
        rg.update_lock(t.root, fmt=2)                 # the format upgrade is no change of contract
        self.assertEqual(self.compare(t, base), [])

    def test_additions_and_experimental_steps_pass(self):
        t, base = self.published()
        t.write(bump(MINI, "0.2.0", lambda s: s["fields"]["size"].__setitem__("max", 5) or s["fields"].pop("color")))
        migration(t, "0.1.0", "0.2.0")
        rg.retire(t.root, "things.color", "0.2.0")
        rg.update_lock(t.root)
        self.assertEqual(self.compare(t, base), [])
        rg.update_lock(t.root, fmt=2)
        t.write(stable(bump(MINI, "1.0.0", lambda s: s["fields"]["size"].__setitem__("max", 5) or s["fields"].pop("color"))))
        t.write(stable(CREATURE), "creatureState")
        t.declare(stable(DECLARED))
        rg.update_lock(t.root)
        self.assertEqual(self.compare(t, base), [])

    def test_a_rewritten_lock_cannot_drop_a_field(self):
        t, base = self.published()
        lock = t.lock()
        del lock["registries"]["things"]["fields"]["color"]
        t.put_lock(lock)
        t.write(bump(MINI, "0.1.1", lambda s: s["fields"].pop("color")))
        self.assertEqual(t.refusals(), [])                         # the tree alone agrees with itself
        self.assertTrue(any("things.color" in e for e in self.compare(t, base)), self.compare(t, base))

    def test_a_rewritten_lock_cannot_renumber(self):
        t, base = self.published()
        lock = t.lock()
        lock["registries"]["things"]["fields"]["size"]["id"] = 42
        t.put_lock(lock)
        self.assertTrue(any("things.size" in e and "42" in e for e in self.compare(t, base)), self.compare(t, base))
        lock["registries"]["things"]["fields"]["size"]["id"] = 1
        lock["registries"]["things"]["id"] = 7
        t.put_lock(lock)
        self.assertTrue(any("things" in e and "7" in e for e in self.compare(t, base)), self.compare(t, base))

    def test_a_fresh_lock_is_no_way_around(self):
        t, base = self.published()
        (t.root / "schema" / "registry" / "ids.lock.json").unlink()
        t.write(bump(MINI, "0.1.0", lambda s: s["fields"].pop("size")))
        rg.update_lock(t.root)
        self.assertEqual(t.refusals(), [])
        r = self.compare(t, base)
        self.assertTrue(any("things.size" in e for e in r), r)
        self.assertTrue(any("things.color" in e for e in r), r)   # renumbered

    def test_a_published_stable_registry_stays_stable(self):
        t, base = self.published(schema=stable(MINI, "0.1.0"))   # format 1, stable at 0.x (gameFunctions today)
        t.write(bump(MINI, "0.2.0", lambda s: s["fields"]["size"].__setitem__("max", 5)))
        migration(t, "0.1.0", "0.2.0")
        rg.update_lock(t.root)                                     # experimental again, so format 1 lets it break
        r = self.compare(t, base)
        self.assertTrue(any("things" in e and "stable" in e for e in r), r)

    def test_a_rewritten_history_is_refused(self):
        t, base = self.published()
        t.write(bump(MINI, "0.1.1", lambda s: s["fields"].__setitem__(
            "weight", {"type": "int", "min": 0, "max": 9, "applies": "now", "ops": "number"})))
        rg.update_lock(t.root)
        lock = t.lock()
        lock["registries"]["things"]["history"] = [{"version": "0.1.1"}]
        lock["registries"]["things"]["since"] = "0.1.1"
        t.put_lock(lock)
        self.assertTrue(any("history" in e for e in self.compare(t, base)), self.compare(t, base))

    def test_retired_names_and_ids_stay(self):
        t = self.tree(instance=CREATURE, declared=DECLARED)
        rg.update_lock(t.root)
        t.write(bump(MINI, "0.2.0", lambda s: s["fields"].pop("color")))
        migration(t, "0.1.0", "0.2.0")
        rg.retire(t.root, "things.color", "0.2.0")
        rg.update_lock(t.root)
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        lock = t.lock()
        del lock["registries"]["things"]["retired"]["color"]
        t.put_lock(lock)
        self.assertTrue(any("things.color" in e for e in self.compare(t, base)), self.compare(t, base))
        lock["registries"]["things"]["fields"]["weight"] = {"id": 2, "since": "0.2.0", "kind": "int", "applies": "now",
                                                            "ops": "number", "readOnly": False, "min": 0, "max": 9}
        lock["registries"]["things"]["retired"]["color"] = {"id": 2, "since": "0.1.0", "retiredIn": "0.2.0"}
        t.put_lock(lock)
        t.write(bump(MINI, "0.2.1", lambda s: s["fields"].pop("color") and s["fields"].__setitem__(
            "weight", {"type": "int", "min": 0, "max": 9, "applies": "now", "ops": "number"})))
        self.assertTrue(any("2" in e and "weight" in e for e in self.compare(t, base)), self.compare(t, base))

    def test_declared_registries_are_compared(self):
        t, base = self.published()
        t.declare(bump(DECLARED, "0.1.1", lambda d: d["fields"].pop("mode")))
        r = self.compare(t, base)
        self.assertTrue(any("kiln:demo.mode" in e for e in r), r)
        t.declare(bump(DECLARED, "0.2.0", lambda d: d["fields"].pop("mode")))
        self.assertEqual(self.compare(t, base), [])                # an experimental breaking line may drop it
        (t.root / "schema" / "registry" / "kiln" / "demo.json").unlink()
        self.assertTrue(any("kiln:demo" in e for e in self.compare(t, base)))

    @unittest.skipUnless(shutil.which("git"), "git is not installed: the git-ref baseline is not tested")
    def test_a_git_ref_is_the_baseline(self):
        t = self.tree(instance=CREATURE, declared=DECLARED)
        rg.update_lock(t.root)
        (t.root / "schema" / "registry" / "things.guide.md").write_text(
            "\n\n".join(f"## {h}\n\nText." for h in rg.GUIDE_SECTIONS) + "\n")
        self.assertEqual(rg.main(["--root", str(t.root)]), 0)

        def git(*a):
            subprocess.run(["git", "-C", str(t.root), "-c", "user.name=t", "-c", "user.email=t@example.invalid", *a],
                           check=True, capture_output=True)
        git("init", "-q")
        git("add", "--", "schema")
        git("commit", "-q", "-m", "published", "--only", "--", "schema")
        git("tag", "v0.0.1")
        self.assertEqual(rg.main(["--root", str(t.root), "--check", "--baseline", "v0.0.1"]), 0)
        lock = t.lock()
        del lock["registries"]["things"]["fields"]["color"]
        t.put_lock(lock)
        t.write(bump(MINI, "0.1.1", lambda s: s["fields"].pop("color")))
        rg.update_lock(t.root)
        self.assertEqual(rg.main(["--root", str(t.root)]), 0)       # the tree agrees with itself
        self.assertEqual(rg.main(["--root", str(t.root), "--check", "--baseline", "v0.0.1"]), 1)
        self.assertEqual(rg.main(["--root", str(t.root), "--check", "--baseline", "no-such-ref"]), 1)


class ReleaseBaseline(Base):
    @unittest.skipUnless(shutil.which("git"), "git is not installed")
    def test_release_discovery_uses_the_latest_reachable_release(self):
        t = self.frozen()
        self.prepare(t)
        def git(*args):
            subprocess.run(["git", "-C", str(t.root), "-c", "user.name=t", "-c", "user.email=t@example.invalid",
                            *args], check=True, capture_output=True)
        git("init", "-q")
        git("add", "--", "schema")
        git("commit", "-qm", "published", "--only", "--", "schema")
        git("tag", "v1.0.0-dev.10")
        lock = t.lock()
        lock["registries"]["things"]["fields"]["size"]["id"] = 42
        t.put_lock(lock)
        self.prepare(t)
        git("commit", "-qm", "preview", "--only", "--", rg.LOCK)
        git("tag", "v1.0.0-rc.1")
        git("commit", "--allow-empty", "-qm", "candidate")
        # Neither an arbitrary v* tag nor a nearer, lower release may hide the change.
        for tag in (None, "v1.0.0-dev.9"):
            with self.subTest(nearer=tag):
                if tag:
                    git("tag", tag, "HEAD^")
                log = self.check(t, "--release-baseline")
                self.assertIn("v1.0.0-dev.10", log)
                self.assertIn("field id", log)

    def test_a_published_api_floor_also_requires_the_freeze(self):
        t = self.tree()
        rg.update_lock(t.root)
        self.prepare(t)
        ledger = t.root / "managed/api-history.tsv"
        ledger.parent.mkdir(parents=True, exist_ok=True)
        ledger.write_text("kind\tproject\tentry\trelease\tmod_api\nmanaged\tKiln.Api\tThing\t1.0.0\t1.0.0\n")
        self.assertIn("format 2", self.check(t, "--release-baseline"))

    def prepare(self, t):
        (t.root / rg.SCHEMA_DIR / "things.guide.md").write_text(
            "\n\n".join(f"## {h}\n\nText." for h in rg.GUIDE_SECTIONS) + "\n")
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(rg.main(["--root", str(t.root)]), 0)

    def check(self, t, *args, env=None, expected=1):
        out = io.StringIO()
        with patch.dict(os.environ, env or {}), contextlib.redirect_stderr(out), contextlib.redirect_stdout(out):
            for key in ("KILN_REGISTRY_BASELINE", "KILN_REGISTRY_BASELINE_DIR"):
                if key not in (env or {}):
                    os.environ.pop(key, None)
            rc = rg.main(["--root", str(t.root), "--check", *args])
        self.assertEqual(rc, expected, out.getvalue())
        return out.getvalue()

    def test_offline_check_requires_a_real_baseline(self):
        t = self.frozen(declared=DECLARED)
        self.prepare(t)
        base = t.snapshot()
        self.addCleanup(shutil.rmtree, base, True)
        for env in ({}, {"KILN_REGISTRY_BASELINE": ""}, {"KILN_REGISTRY_BASELINE": "missing-ref"}):
            with self.subTest(env=env):
                self.assertIn("baseline", self.check(t, env=env))
        self.assertIn("baseline", self.check(t, "--baseline-dir", str(t.root)))
        self.assertIn("baseline", self.check(t, "--baseline", ""))
        self.assertIn("held to", self.check(t, "--baseline-dir", str(base), expected=0))
        self.assertIn("held to", self.check(t, env={"KILN_REGISTRY_BASELINE_DIR": str(base)}, expected=0))
        lock = t.lock()
        lock["registries"]["things"]["fields"]["size"]["id"] = 42
        t.put_lock(lock)
        self.prepare(t)
        self.assertIn("field id", self.check(t, "--baseline-dir", str(base)))
        self.assertIn("baseline", self.check(t, env={"KILN_REGISTRY_BASELINE": ""}))

    def test_api_1x_cannot_revert_to_an_offline_legacy_lock(self):
        t = self.tree()
        rg.update_lock(t.root)
        self.prepare(t)
        self.check(t, env={"KILN_REGISTRY_BASELINE": ""}, expected=0)
        mods = t.root / "managed/Kiln.Api/Mods.cs"
        mods.parent.mkdir(parents=True, exist_ok=True)
        mods.write_text('public const string ApiVersion = "1.0.0";\n')
        self.assertIn("format 2", self.check(t, env={"KILN_REGISTRY_BASELINE": ""}))
        mods.write_text('    public const string ApiVersion = "1.1.0";\n')
        self.assertIn("format 2", self.check(t, "--release-baseline"))
        mods.write_text('    public const string ApiVersion="1.1.0";\n')
        self.assertIn("format 2", self.check(t, "--release-baseline"))
        mods.unlink()
        (t.root / "VERSION").write_text("1.0.0-dev\n")
        self.assertIn("format 2", self.check(t))

    def test_legacy_ci_missing_tag_and_explicit_bad_ref(self):
        t = self.tree()
        rg.update_lock(t.root)
        self.prepare(t)
        for env in ({}, {"KILN_REGISTRY_BASELINE": ""}):
            self.assertIn("legacy 0.x", self.check(t, "--release-baseline", env=env, expected=0))
        self.assertIn("baseline", self.check(t, "--release-baseline", env={"KILN_REGISTRY_BASELINE": "absent"}))
        rg.update_lock(t.root, fmt=2)
        self.assertIn("missing registry baseline", self.check(t, "--release-baseline"))

    @unittest.skipUnless(shutil.which("git"), "git is not installed")
    def test_a_dirty_lock_cannot_make_the_only_candidate_tag_independent(self):
        t = self.frozen()
        lock = t.lock()
        lock["registries"]["things"]["fields"]["size"]["id"] = 42
        t.put_lock(lock)
        self.prepare(t)
        git = ["git", "-C", str(t.root), "-c", "user.name=t", "-c", "user.email=t@example.invalid"]
        for args in (["init", "-q"], ["add", "--", "schema"], ["commit", "-qm", "candidate", "--only", "--", "schema"],
                     ["tag", "v1.0.0"]):
            subprocess.run(git + args, check=True, capture_output=True)
        # The ID change is already in the tag. Neither an extra key nor an independent
        # additive working copy edit can make that tag a predecessor of itself.
        lock["registries"]["things"]["note"] = "review"
        t.put_lock(lock)
        with self.subTest(edit="ignored metadata"):
            self.assertIn("missing registry baseline", self.check(t, "--release-baseline"))
        t.write(bump(stable(MINI), "1.0.1", lambda d: d["fields"]["size"].update(max=20)))
        rg.update_lock(t.root)
        self.prepare(t)
        with self.subTest(edit="additive"):
            self.assertIn("missing registry baseline", self.check(t))

    @unittest.skipUnless(shutil.which("git"), "git is not installed")
    def test_tagged_candidate_and_beta_are_not_predecessors(self):
        t = self.frozen()
        self.prepare(t)
        def git(*args):
            subprocess.run(["git", "-C", str(t.root), "-c", "user.name=t", "-c", "user.email=t@example.invalid",
                            *args], check=True, capture_output=True)
        git("init", "-q")
        git("add", "--", "schema")
        git("commit", "-qm", "published", "--only", "--", "schema")
        git("tag", "v1.0.0")
        # Without an older tag, a whitespace-only diff must still fail the independent check.
        with (t.root / rg.LOCK).open("a") as f:
            f.write("\n")
        self.assertIn("baseline", self.check(t, "--release-baseline"))
        lock = t.lock()
        lock["registries"]["things"]["fields"]["size"]["id"] = 42
        t.put_lock(lock)
        self.prepare(t)
        # Still diagnose a dirty ID change against tagged HEAD, even without its predecessor.
        self.assertIn("field id", self.check(t, "--release-baseline"))
        git("commit", "-qm", "beta", "--only", "--", rg.LOCK)
        git("tag", "v1.0.1-beta.1")
        git("commit", "--allow-empty", "-qm", "candidate")
        git("tag", "v1.0.1")
        self.assertIn("v1.0.0", self.check(t))
        self.assertIn("baseline", self.check(t, "--baseline", "HEAD"))
        self.assertIn("baseline", self.check(t, env={"KILN_REGISTRY_BASELINE": "v1.0.1-beta.1"}))
        # Unrelated edits after tagging must not turn the candidate into its own only comparison.
        with (t.root / rg.LOCK).open("a") as f:
            f.write("\n")
        self.assertIn("field id", self.check(t, "--release-baseline"))


if __name__ == "__main__":
    unittest.main(verbosity=1)
