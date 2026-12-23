#!/usr/bin/env python3
"""The numbered test mod (mods/tests/vfx-cap-test) as its generator writes it; nothing is built, installed or run."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[4]
spec = importlib.util.spec_from_file_location("capacity_generator", ROOT / "mods/tests/vfx-cap-test/generate.py")
generator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(generator)
RED, GREEN, BLUE = "#ff3030", "#30ff50", "#4070ff"


class Fixtures(unittest.TestCase):
    def test_the_numbers_are_the_tables(self):
        self.assertEqual(generator.GAME_VFX, 1611)
        self.assertEqual(generator.ROOM, 2485)
        self.assertEqual(generator.CASES, (437, 438, 2485, 2486))

    def test_each_case_is_a_mod_with_marked_effects(self):
        marked = {437: {437: RED}, 438: {437: RED, 438: GREEN}, 2485: {437: RED, 438: GREEN, 2485: BLUE},
                  2486: {437: RED, 438: GREEN, 2486: BLUE}}
        with tempfile.TemporaryDirectory() as scratch:
            for count, want in marked.items():
                with self.subTest(count=count):
                    output = Path(scratch) / str(count)
                    self.assertEqual(generator.generate(count, output)["fits"], count <= 2485)
                    manifest = json.loads((output / "kiln.mod.json").read_text(encoding="utf-8"))
                    self.assertEqual((manifest["id"], manifest["entryAssembly"]), ("vfx-cap-test", "VfxCapTest.dll"))
                    effects = json.loads((output / "blocks/vfx.json").read_text(encoding="utf-8"))["vfx"]
                    # the order of the blocks is the order of registration: effect N must be cap_N
                    self.assertEqual(list(effects), [f"cap_{n:04d}" for n in range(1, count + 1)])
                    colours = {n: block["particles"][0]["color"] for n, block in enumerate(effects.values(), 1)}
                    self.assertEqual({n: c for n, c in colours.items() if c != generator.OTHER}, want)
                    self.assertTrue((output / "VfxCapacityFixture.cs").is_file())
                    for reference in ET.parse(output / "VfxCapTest.csproj").findall(".//ProjectReference"):
                        self.assertTrue(Path(reference.attrib["Include"]).is_file(), reference.attrib["Include"])
                    with self.assertRaises(FileExistsError):
                        generator.generate(count, output)

    def test_refuses_the_worktree_and_other_counts(self):
        with self.assertRaises(ValueError):
            generator.generate(437, ROOT / "mods/tests/vfx-cap-test/out")
        with tempfile.TemporaryDirectory() as scratch, self.assertRaises(ValueError):
            generator.generate(473, Path(scratch) / "473")


if __name__ == "__main__":
    unittest.main()
