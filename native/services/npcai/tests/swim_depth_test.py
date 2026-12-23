#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The depth a creature swims at, `Locomotion.waterConfig.minSwimWaterDepth` (docs/kiln/modding/npc-blocks.md, "Where it begins to
swim"; docs/re/npc-internals.md 3.9): the path is in every build's type record, and the game's one swim-or-walk decision reads
that field for both, beginning and stopping.

python3 -I native/services/npcai/tests/swim_depth_test.py

It reads files only; nothing is launched or written. The second test is skipped without any game executable.
"""
import json
import re
import sys
import unittest
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
BIN = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")
PATH = "Locomotion.waterConfig.minSwimWaterDepth"
# begins: the water at its feet (ctx+0x5c) against the field; stops: that and the height under its feet (ctx+0x58) against it
BEGINS = rb"\xF3\x0F\x10\x88(....)\xF3\x0F\x10\x43\x5C\x0F\x2F\xC1\x0F\x82"
STOPS = rb"\xF3\x0F\x10\x4B\x5C.{4}.{3}\xF3\x0F\x58\x4B\x58\xF3\x0F\x10\x80(....)\x0F\x2F\xC1\x73"


def field(types, path):
    """(offset, type) of a field of a component, struct by struct."""
    by_name = {t["name"]: t for t in types}
    component, *names = path.split(".")
    here, offset, kind = by_name[component], 0, None
    for name in names:
        one = next(f for f in here["fields"] if f["name"] == name)
        offset, kind = offset + one["offset"], one["type"]
        here = by_name.get(kind.split("::")[-1])
    return offset, kind


class SwimDepth(unittest.TestCase):
    def test_the_path_is_a_number_in_every_type_record(self):
        seen = 0
        for file in sorted((ROOT / "sigdb/types").glob("*/*.json")):
            types = json.loads(file.read_text(encoding="utf-8"))["types"]
            if not any(t["name"] == "LocomotionWaterConfig" for t in types):
                continue  # a partial record
            seen += 1
            self.assertEqual((0x1FC, "keen::float32"), field(types, PATH), file.name)
        self.assertGreaterEqual(seen, 11)

    def test_one_field_decides_both_ways(self):
        seen = 0
        for exe in sorted(BIN.glob("*/enshrouded*.exe")):
            seen += 1
            data = exe.read_bytes()
            for what, pattern in (("begins", BEGINS), ("stops", STOPS)):
                found = [int.from_bytes(m.group(1), "little") for m in re.finditer(pattern, data, re.S)]
                self.assertEqual([0x1FC], found, f"{exe.parent.name}: {what}")
        if not seen:
            self.skipTest("no game executables on this machine")


if __name__ == "__main__":
    unittest.main()
