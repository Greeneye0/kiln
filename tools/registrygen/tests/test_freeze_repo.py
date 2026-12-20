#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The registry freeze on this repository's own schemas (tests/test_freeze.py has the rules on small fixtures): the opt-in
upgrade of the real ids.lock.json to format 2 on a disposable copy keeps every id, version and history and changes no
generated file, it is idempotent, a simulated freeze of every registry to stable 1.0.0 goes through and keeps every id, a
breaking change cannot ride it, and the tree holds against its own files and an explicit release baseline.

Only schema/ is copied (into a temporary directory); everything else the generator reads is a symlink to the repository,
which is read and never written. Run: python3 -I tools/registrygen/tests/test_freeze_repo.py
"""
import json
import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import registrygen as rg  # noqa: E402

fz = rg._freeze()
REPO = HERE.parents[2]
SCHEMA = REPO / rg.SCHEMA_DIR
SKIP = {".git", "schema"}


class Copy:
    """A disposable root: schema/ copied, every other top-level entry of the repository a symlink."""

    def __init__(self):
        self.root = Path(tempfile.mkdtemp(prefix="registrygen-freeze-repo-"))
        shutil.copytree(REPO / "schema", self.root / "schema", symlinks=True)
        for p in REPO.iterdir():
            if p.name not in SKIP:
                (self.root / p.name).symlink_to(p, target_is_directory=p.is_dir())

    def close(self):
        shutil.rmtree(self.root, ignore_errors=True)

    @property
    def lock_path(self):
        return self.root / rg.LOCK

    def lock(self):
        return rg.read_lock(self.root)

    def schemas(self):
        """{name: path} of the copy's registry schemas (not the lock, not migrations, not guides)."""
        return {p.stem: p for p in sorted((self.root / rg.SCHEMA_DIR).glob("*.json")) if p.name != "ids.lock.json"}

    def declared(self):
        return {"kiln:" + p.stem: p for p in sorted((self.root / fz.DECLARED_DIR).glob("*.json"))}


def ids_of(lock):
    """Every id and history the lock holds, the format-1 part: what no format change may touch."""
    out = {}
    for name, lr in lock.get("registries", {}).items():
        out[name] = {"id": lr["id"], "since": lr.get("since"), "kind": lr.get("kind"),
                     "fields": {p: (f["id"], f["since"]) for p, f in lr.get("fields", {}).items()},
                     "retired": {p: (f["id"], f.get("since"), f.get("retiredIn")) for p, f in lr.get("retired", {}).items()}}
    return out, lock.get("retiredRegistries", {})


def keys(obj):
    if isinstance(obj, dict):
        for k, v in obj.items():
            yield k
            yield from keys(v)
    elif isinstance(obj, list):
        for v in obj:
            yield from keys(v)


class RepoFreeze(unittest.TestCase):

    @classmethod
    def setUpClass(cls):
        cls.model = rg.load(REPO)
        cls.lock1 = rg.read_lock(REPO)
        refuse, pending = rg.transition(cls.model, cls.lock1)
        if refuse or pending:
            raise AssertionError("the tree's schemas and ids.lock.json disagree: " + "; ".join((refuse + pending)[:5]))

    def setUp(self):
        self.c = Copy()
        self.addCleanup(self.c.close)

    def upgraded(self):
        rg.update_lock(self.c.root, fmt=2)
        return self.c.lock()

    def test_all_published_registries_load(self):
        self.assertEqual(sorted(self.model.declared), sorted(self.c.declared()))
        published = {"clearance", "gemSockets", "itemCosts", "lootTables", "modValues", "movementProfiles",
                     "playerRules", "rarityRolls", "stationMenus", "toolFamilies"}
        self.assertLessEqual({"kiln:" + name for name in published}, set(self.model.declared))
        names = set(self.model.registries)
        self.assertGreaterEqual(len(names), 54)
        self.assertFalse(names & set(self.model.declared), "a declared registry is no generated registry")
        self.assertEqual(len(names) + len(self.model.declared), len(self.c.schemas()) + len(self.c.declared()))

    def test_lock_without_format_keeps_the_lock_byte_for_byte(self):
        before = self.c.lock_path.read_bytes()
        rg.update_lock(self.c.root)
        self.assertEqual(self.c.lock_path.read_bytes(), before)

    def test_upgrade_keeps_every_id_and_changes_no_output(self):
        after = self.upgraded()
        self.assertEqual(after["format"], 2)
        self.assertEqual(ids_of(after), ids_of(self.lock1))
        for name, lr in self.lock1["registries"].items():
            nr = after["registries"][name]
            self.assertEqual(nr["version"], lr["version"], name)
            self.assertEqual(nr["history"], lr["history"], name)        # difficultyUi's breaking step included
            for path, f in lr["fields"].items():
                kept = {k: v for k, v in nr["fields"][path].items() if k in f}
                self.assertEqual(kept, f, f"{name}.{path}: every format-1 record is kept as it is")
            for row in self.model.registries[name].rows:
                self.assertEqual(nr["fields"][row.path].get("joinedClient", "unknown"),
                                 row.spec.get("joinedClient", "unknown"), row.qualified)
            self.assertIn(nr["stability"], fz.STABILITY)
            self.assertIn("contract", nr)
            self.assertEqual("actions" in nr, nr.get("kind") == "instance", name)
        self.assertEqual(sorted(after["declared"]), sorted(self.model.declared))
        self.assertNotIn("id", set(keys(after["declared"])), "a declared registry's ids are given at run time")
        self.assertEqual(fz.integrity_errors(after), [])
        model = rg.load(self.c.root)
        self.assertEqual(rg.transition(model, after), ([], []))
        self.assertEqual(rg.stale(self.c.root, rg.render(model, after)), [], "the upgrade changes no generated file")
        self.assertEqual(rg.migration_steps(model, after), rg.migration_steps(self.model, self.lock1))

    def test_gamefunctions_stable_at_0x_is_kept(self):
        lr = self.upgraded()["registries"].get("gameFunctions")
        if lr is None:
            self.skipTest("no gameFunctions registry")
        doc = json.loads((SCHEMA / "gameFunctions.json").read_text(encoding="utf-8"))
        if doc.get("stability") != "stable":
            self.skipTest("gameFunctions is not stable in this tree")
        old = self.lock1["registries"]["gameFunctions"]
        self.assertEqual((lr["stability"], lr["frozen"]), ("stable", old.get("frozen", old["version"])))

    def test_upgrade_and_lock_are_idempotent(self):
        self.upgraded()
        once = self.c.lock_path.read_bytes()
        rg.update_lock(self.c.root)
        self.assertEqual(self.c.lock_path.read_bytes(), once)
        rg.update_lock(self.c.root, fmt=2)
        self.assertEqual(self.c.lock_path.read_bytes(), once)
        with self.assertRaises(rg.LockError):
            rg.update_lock(self.c.root, fmt=1)
        self.assertEqual(self.c.lock_path.read_bytes(), once)

    def freeze_all(self):
        """Every registry and declared registry to stable 1.0.0 (only version, stability and experimentalId change)."""
        for path in list(self.c.schemas().values()) + list(self.c.declared().values()):
            d = json.loads(path.read_text(encoding="utf-8"))
            if rg.vtuple(d.get("version", "0.0.0"))[0] == 0:
                d["version"] = fz.FREEZE_TO
            d["stability"] = "stable"
            d.pop("experimentalId", None)
            path.write_text(json.dumps(d, indent=2) + "\n", encoding="utf-8")

    def test_a_simulated_freeze_keeps_every_id(self):
        upgraded = self.upgraded()
        self.freeze_all()
        model = rg.load(self.c.root)
        refuse, _ = rg.transition(model, upgraded)
        self.assertEqual(refuse, [], "the freeze step is additive and needs no migration")
        rg.update_lock(self.c.root)
        frozen = self.c.lock()
        self.assertEqual(ids_of(frozen), ids_of(self.lock1))
        for name, lr in frozen["registries"].items():
            self.assertEqual(lr["stability"], "stable", name)
            self.assertEqual(lr["history"][:len(upgraded["registries"][name]["history"])],
                             upgraded["registries"][name]["history"], name)
            if rg.vtuple(upgraded["registries"][name]["version"])[0] == 0:
                self.assertEqual(lr["history"][-1], {"version": fz.FREEZE_TO, "freeze": True}, name)
        for name, ld in frozen["declared"].items():
            self.assertEqual(ld["stability"], "stable", name)
            if fz.major(upgraded["declared"][name]["version"]) == 0:
                self.assertEqual((ld["frozen"], ld["history"][-1]),
                                 (fz.FREEZE_TO, {"version": fz.FREEZE_TO, "freeze": True}), name)
        self.assertEqual(fz.integrity_errors(frozen), [])
        model = rg.load(self.c.root)
        self.assertEqual(rg.transition(model, frozen), ([], []))
        before = {r.qualified: rg.field_id(self.lock1, r) for reg in self.model.registries.values() for r in reg.rows}
        after = {r.qualified: rg.field_id(frozen, r) for reg in model.registries.values() for r in reg.rows}
        self.assertEqual(after, before, "every field keeps its id ((registry id << 16) | field id)")
        self.assertEqual(rg.migration_steps(model, frozen), rg.migration_steps(self.model, self.lock1))
        for path, output in rg.render(model, frozen).items():
            if path.endswith(".cs"):
                self.assertNotIn('Experimental("KILNX031"', output, path)
                self.assertNotIn('Experimental("KILNX032"', output, path)

    def narrow_one(self, version):
        """A real field's range narrowed (a breaking change), with the given registry version; returns its name."""
        for name, path in self.c.schemas().items():
            reg = self.model.registries.get(name)
            if reg is None or reg.function or reg.instance:
                continue
            for key, spec in json.loads(path.read_text(encoding="utf-8")).get("fields", {}).items():
                if spec.get("type") in ("int", "float") and isinstance(spec.get("max"), (int, float)) \
                        and isinstance(spec.get("min"), (int, float)) and spec["max"] > spec["min"]:
                    d = json.loads(path.read_text(encoding="utf-8"))
                    d["fields"][key]["max"] = spec["min"]
                    d["version"] = version if rg.vtuple(version) >= rg.vtuple(reg.version) else reg.version
                    d["stability"] = "stable"
                    d.pop("experimentalId", None)
                    path.write_text(json.dumps(d, indent=2) + "\n", encoding="utf-8")
                    return f"{name}.{key}"
        self.skipTest("no numeric field with a range to narrow")

    def test_a_breaking_change_cannot_ride_the_freeze(self):
        self.upgraded()
        q = self.narrow_one(fz.FREEZE_TO)
        refuse, _ = rg.transition(rg.load(self.c.root), self.c.lock())
        expected = "freeze" if fz.major(self.model.registries[q.split(".")[0]].version) == 0 else "stable"
        self.assertTrue(any(q in e and expected in e for e in refuse), refuse)
        with self.assertRaises(rg.LockError):
            rg.update_lock(self.c.root)

    def test_a_stable_registry_refuses_a_breaking_step_with_its_migration(self):
        self.upgraded()
        self.freeze_all()
        rg.update_lock(self.c.root)
        q = self.narrow_one("2.0.0")
        name = q.split(".")[0]
        mig = self.c.root / rg.SCHEMA_DIR / "migrations" / f"{name}-1.0.0-2.0.0.json"
        mig.write_text(json.dumps({"registry": name, "from": "1.0.0", "to": "2.0.0", "ids": {}, "fields": {}}) + "\n",
                       encoding="utf-8")
        refuse, _ = rg.transition(rg.load(self.c.root), self.c.lock())
        self.assertTrue(any(name in e and "no breaking step" in e for e in refuse), refuse)

    def test_format_1_refuses_a_freeze_without_the_upgrade(self):
        if self.lock1["format"] != 1:
            self.skipTest("the repository has already converted, legacy fixtures run in test_freeze")
        self.freeze_all()
        refuse, _ = rg.transition(rg.load(self.c.root), self.c.lock())
        self.assertTrue(refuse and all("format 2" in e for e in refuse), refuse[:5])

    def test_the_tree_holds_against_itself(self):
        base = fz.baseline_from_dir(REPO)
        self.assertEqual(fz.baseline_errors(self.model, self.lock1, base), [])
        upgraded = self.upgraded()
        self.assertEqual(fz.baseline_errors(rg.load(self.c.root), upgraded, base), [], "the upgrade is no change of contract")
        converted = fz.baseline_from_dir(self.c.root)
        self.freeze_all()
        rg.update_lock(self.c.root)
        self.assertEqual(fz.baseline_errors(rg.load(self.c.root), self.c.lock(), base), [], "nor is the freeze step")
        self.assertEqual(fz.baseline_errors(rg.load(self.c.root), self.c.lock(), converted), [])
        frozen = fz.baseline_from_dir(self.c.root)
        self.assertEqual(fz.baseline_errors(rg.load(self.c.root), self.c.lock(), frozen), [])

    def test_a_partial_export_cannot_hide_a_declared_registry(self):
        path = self.c.declared()["kiln:playerRules"]
        if self.lock1["format"] == 1:
            # The legacy lock does not name declarations. Only the comparison can detect the missing file.
            original = path.read_bytes()
            path.unlink()
            base = fz.baseline_from_dir(self.c.root)
            errors = fz.baseline_errors(self.model, self.lock1, base)
            self.assertTrue(any("kiln:playerRules" in e and "baseline" in e for e in errors), errors)
            path.write_bytes(original)
        candidate = self.upgraded()
        path.unlink()
        with self.assertRaisesRegex(rg.LockError, "declared schemas disagree"):
            fz.baseline_from_dir(self.c.root)
        # A truncated export may omit the lock entry and its schema together.
        lock = self.c.lock()
        del lock["declared"]["kiln:playerRules"]
        rg.write_lock(self.c.root, lock)
        errors = fz.baseline_errors(self.model, candidate, fz.baseline_from_dir(self.c.root))
        self.assertTrue(any("kiln:playerRules" in e and "baseline" in e for e in errors), errors)

    def test_a_partial_export_cannot_hide_a_gate_registry(self):
        for fmt in (1, 2):
            if fmt < self.lock1["format"]:
                continue
            with self.subTest(fmt=fmt):
                candidate = rg.update_lock(self.c.root, fmt=fmt)
                lock = self.c.lock()
                path = self.c.schemas()["localAudio"]
                saved = path.read_bytes()
                path.unlink()
                del lock["registries"]["localAudio"]
                rg.write_lock(self.c.root, lock)
                base = fz.baseline_from_dir(self.c.root)
                errors = fz.baseline_errors(self.model, candidate, base)
                path.write_bytes(saved)
                (self.c.root / rg.LOCK).write_bytes((REPO / rg.LOCK).read_bytes())
                self.assertTrue(any("localAudio" in e and "baseline" in e for e in errors), errors)

    def test_cutover_requires_the_original_schemas_to_graduate(self):
        lock = self.upgraded()
        base = fz.baseline_from_dir(self.c.root)
        with patch.object(fz, "stable_api", return_value=True):
            errors = fz.baseline_errors(self.model, lock, base)
            registries = {**self.model.registries, **self.model.declared}
            committed = fz.LEGACY_NATIVE | fz.LEGACY_DECLARED
            self.assertEqual(len(committed), 64)
            unpublished = {name for name in committed if fz.major(registries[name].version) == 0}
            self.assertEqual({e.split(": ", 1)[0] for e in errors}, unpublished)
            self.freeze_all()
            # A new experimental registry can still start at 0.x on the stable API.
            future = json.loads(self.c.declared()["kiln:itemCosts"].read_text())
            future.update(registry="kiln:future", typeName="KilnFuture", version="0.1.0",
                          stability="experimental", experimentalId="KILNX031")
            (self.c.root / fz.DECLARED_DIR / "future.json").write_text(json.dumps(future))
            frozen = rg.update_lock(self.c.root)
            self.assertEqual(fz.baseline_errors(rg.load(self.c.root), frozen, base), [])

    def test_no_missing_function_metadata_in_an_apparently_current_lock(self):
        for fmt in (1, 2):
            if fmt < self.lock1["format"]:
                continue
            with self.subTest(fmt=fmt):
                lock = rg.update_lock(self.c.root, fmt=fmt)
                fields = lock["registries"]["gameFunctions"]["fields"]
                name = next(n for n, f in fields.items() if f["taps"] == [])
                del fields[name]["taps"]
                rg.write_lock(self.c.root, lock)
                errors = rg.lock_errors(self.model, lock)
                self.assertTrue(any(name in e for e in errors), errors)
                rg.update_lock(self.c.root)
                fz.baseline_from_dir(self.c.root)

    def test_legacy_declared_patch_is_not_a_break_before_graduation(self):
        if self.lock1["format"] != 1:
            self.skipTest("the repository has already converted, legacy fixtures run in test_freeze")
        base = fz.baseline_from_dir(REPO)
        path = self.c.declared()["kiln:itemCosts"]
        d = json.loads(path.read_text())
        d["fields"]["count"]["max"] -= 1
        major, minor, patch = rg.vtuple(d["version"])
        d["version"] = f"{major}.{minor}.{patch + 1}"
        path.write_text(json.dumps(d))
        self.upgraded()
        self.freeze_all()
        lock = rg.update_lock(self.c.root)
        decl = lock["declared"]["kiln:itemCosts"]
        decl["since"] = "0.0.1"
        decl["history"][0]["breaking"] = True
        decl["history"].insert(0, {"version": decl["since"]})
        rg.write_lock(self.c.root, lock)
        model = rg.load(self.c.root)
        errors = rg.lock_errors(model, lock) + fz.baseline_errors(model, lock, base)
        self.assertTrue(any("kiln:itemCosts.count" in e for e in errors), errors)

    def test_a_rewritten_lock_does_not_get_round_the_baseline(self):
        base = fz.baseline_from_dir(REPO)
        self.upgraded()
        lock = self.c.lock()
        name = next(n for n, lr in lock["registries"].items() if lr.get("fields"))
        lr = lock["registries"][name]
        path, f = next(iter(lr["fields"].items()))
        lr["fields"][path] = dict(f, id=max(x["id"] for x in lr["fields"].values()) + 1)   # renumbered by hand
        lr["history"] = lr["history"][-1:]                                                  # history rewritten
        rg.write_lock(self.c.root, lock)
        errs = fz.baseline_errors(rg.load(self.c.root), self.c.lock(), base)
        self.assertTrue(any(f"{name}.{path}" in e and "id" in e for e in errs) or any("history" in e for e in errs), errs)

    def test_the_last_release(self):
        # Runner tag sets vary independently of the checkout. Discovery is covered with
        # isolated repositories in test_freeze.py. Only compare a supplied predecessor here.
        if not (os.environ.get("KILN_REGISTRY_BASELINE") or os.environ.get("KILN_REGISTRY_BASELINE_DIR")):
            self.skipTest("supply KILN_REGISTRY_BASELINE or KILN_REGISTRY_BASELINE_DIR to compare a release")
        base = fz.checked_baseline(self.model, self.lock1, ci=True)
        self.assertIsNotNone(base)
        self.assertEqual(fz.baseline_errors(self.model, self.lock1, base), [], f"the tree against {base.label}")
        upgraded = self.upgraded()
        self.assertEqual(fz.baseline_errors(rg.load(self.c.root), upgraded, base), [])
        self.freeze_all()
        rg.update_lock(self.c.root)
        self.assertEqual(fz.baseline_errors(rg.load(self.c.root), self.c.lock(), base), [], "the freeze against the release")


if __name__ == "__main__":
    unittest.main()
