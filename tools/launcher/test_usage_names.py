#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests of usage_names.py: python3 -I tools/launcher/test_usage_names.py"""
import contextlib
import io
import json
import re
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import usage_names  # noqa: E402

ROOT = HERE.parents[1]


def tree(files):
    d = tempfile.TemporaryDirectory()
    for rel, text in files.items():
        p = Path(d.name) / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text if isinstance(text, str) else json.dumps(text), encoding="utf-8")
    return d


FAKE = {
    "sigdb/symbols/client.d/a.json": {"symbols": {"ui/B": {}, "ui/A": {}, "@shared": {}, "SimStep": {}}},
    "sigdb/symbols/server.d/b.json": {"symbols": {"ui/A": {}, "emf/NpcWorker": {}, "set/Hit": {}, "shroudlink/mark_sent": {}},
                                      "sigs": {"ui/Typed": {}, "emf/Typed": {}}, "sites": {"ui/A.Site": {}, "set/Site": {}},
                                      "features": {"ui.notAHook": {}}},
    "schema/registry/gameFunctions.json": {"entries": [
        {"id": "items.equipItem", "symbol": "items/EquipItem"},
        {"id": "emf.uiFrame", "symbol": "emf/UiFrame"},
        {"id": "set.combatXp", "symbol": "set/CombatXp"},
        {"id": "renamed.fromAnotherMod", "symbol": "shroudlink/loot_slot"},
    ]},
    "schema/registry/ids.lock.json": {"registries": {"recipes": {}, "items": {}}},
    "schema/registry/kiln/x.json": {"registry": "kiln:clearance"},
    "managed/Kiln.Api/PublicAPI.Shipped.txt":
        "#nullable enable\nKiln.KilnEvent\nKiln.IEntityEvent\nKiln.Mods\nKiln.KilnEvent.KilnEvent() -> void\n",
    "managed/services/Kiln.Foo/PublicAPI.Shipped.txt":
        "#nullable enable\nKiln.Foos.GoneEvent\nKiln.Foos.IssueEvent\nKiln.Foos.Box<T>\nKiln.Foos.BoxEvent<T>\nKiln.Foos.EventKind\n",
    "managed/services/Kiln.Foo/PublicAPI.Unshipped.txt":
        "#nullable enable\n[KILNX001]Kiln.Foos.FooEvent\n*REMOVED*Kiln.Foos.GoneEvent\n",
}


class Names(unittest.TestCase):
    def test_only_kilns_own_names_sorted(self):
        with tree(FAKE) as d:
            got = json.loads(usage_names.generate(d))
        self.assertEqual(list(got), ["v", "hooks", "gameFunctions", "registries", "events", "api"])
        self.assertEqual(got, {
            "v": 1,
            "hooks": ["SimStep", "items/EquipItem", "ui/A", "ui/A.Site", "ui/B", "ui/Typed"],
            "gameFunctions": ["items.equipItem"],
            "registries": ["items", "kiln:clearance", "recipes"],
            "events": ["Kiln.Foos.BoxEvent", "Kiln.Foos.FooEvent", "Kiln.Foos.IssueEvent", "Kiln.KilnEvent"],
            "api": ["Kiln.Api", "Kiln.Foo"],
        })

    def test_same_sources_same_bytes(self):
        with tree(FAKE) as a, tree(dict(reversed(list(FAKE.items())))) as b:
            self.assertEqual(usage_names.generate(a), usage_names.generate(b))
            self.assertTrue(usage_names.generate(a).endswith("}\n"))

    def test_check_says_what_is_stale(self):
        with tree(FAKE) as d:
            out = Path(d) / "names.json"
            self.assertEqual(usage_names.main(["--tree", d, "--out", str(out)]), 0)
            self.assertEqual(usage_names.main(["--tree", d, "--out", str(out), "--check"]), 0)
            out.write_text(out.read_text().replace('"ui/B"', '"ui/Z"'))
            said = io.StringIO()
            with contextlib.redirect_stdout(said):
                self.assertEqual(usage_names.main(["--tree", d, "--out", str(out), "--check"]), 1)
            self.assertIn('+ "ui/B"', said.getvalue())
            self.assertIn('- "ui/Z"', said.getvalue())
            out.unlink()
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(usage_names.main(["--tree", d, "--out", str(out), "--check"]), 1)

    def test_the_committed_file_is_current_and_holds_no_other_projects_names(self):
        self.assertEqual(usage_names.main(["--check"]), 0)
        got = json.loads((ROOT / usage_names.OUT).read_text(encoding="utf-8"))
        for name in got["hooks"]:
            self.assertFalse(name.startswith(("emf/", "set/", "shroudlink/", "@")), name)
        for name in got["gameFunctions"]:
            self.assertFalse(name.startswith(("emf.", "set.", "shroudlink.")), name)
        self.assertIn("items/AttrFind", got["hooks"])
        self.assertIn("items.equipItem", got["gameFunctions"])
        self.assertIn("items", got["registries"])
        self.assertIn("kiln:clearance", got["registries"])
        self.assertIn("Kiln.ImpactStartedEvent", got["events"])
        self.assertIn("Kiln.PlayerEvent", got["events"])  # delivered by a C# event, not a KilnEvent
        self.assertIn("Kiln.Vfx", got["api"])
        self.assertGreater(len(got["events"]), 200)
        # what the receiver takes: at most 20,000 names of at most 200 characters in at most 2 MB
        all_names = [n for k in got if k != "v" for n in got[k]]
        self.assertLess(len(all_names), 20_000)
        self.assertTrue(all(0 < len(n) <= 200 and n.isprintable() for n in all_names))
        self.assertLess((ROOT / usage_names.OUT).stat().st_size, 2 * 1024 * 1024)

    def test_every_assembly_of_kilns_is_an_api_area_or_listed_as_none(self):
        # a copy of one beside a mod is Kiln's use, never the mod's (crates/kiln-manage usage_counts NOT_AREAS)
        rust = (ROOT / "crates/kiln-manage/src/usage_counts/mod.rs").read_text(encoding="utf-8")
        listed = set(re.findall(r'"(Kiln\.[^"]+)"', rust.split("const NOT_AREAS", 1)[1].split("];", 1)[0]))
        areas = set(json.loads((ROOT / usage_names.OUT).read_text(encoding="utf-8"))["api"])
        packaging = {"Kiln.Api.Ref", "Kiln.TestKit.Pack"}  # they make packages, no assembly of their own
        for project in sorted((ROOT / "managed").rglob("*.csproj")):
            parts = project.relative_to(ROOT).parts
            if {"tests", "bin", "obj"} & set(parts):
                continue
            named = re.search(r"<AssemblyName>([^<$]+)</AssemblyName>", project.read_text(encoding="utf-8"))
            name = named.group(1) if named else project.stem
            if name.startswith("Kiln.") and name not in packaging:
                self.assertIn(name, areas | listed, project)
        self.assertFalse(areas & listed, "an API area is not also none")


if __name__ == "__main__":
    unittest.main()
