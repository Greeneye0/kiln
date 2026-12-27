#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Hit shapes on joints (sigdb creatures.hit_shapes, since mod API 0.2.80) on explicit, read-only executable copies.

    python3 -I native/services/creatures/tests/hit_shapes_sigdb_test.py --server <exe> --client <exe> ...

Each copy must be one of the builds with a build record. Checked, with the side's whole composed sigdb:
- on the newest builds (NEWEST) the feature is on, every offset is the one Kiln reads by, and the hooked function is the
  one the game's own graph step calls to export its slots;
- on every other given build it is wholly on or wholly off (an off build keeps the body's own colliders);
- a build record that lists the feature says what the resolve says; the newest builds' records list it.
No executable is launched or modified.
"""
import argparse
import hashlib
import json
from pathlib import Path
import sys
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools" / "sigport"))

from peimg import Image  # noqa: E402
from sides import merged  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

FEATURE = "creatures.hit_shapes"
HOOK = "anim/ExportJoints"
NEWEST = {"client": 27410447, "server": 27410843}
OFFSETS = {
    "anim/instance.slots": 0x640, "anim/instance.pose": 0x5E0, "anim/pose.joint_count": 0x38,
    "anim/sys.generations": 0x50, "anim/sys.instances": 0x38, "anim/instance.stride": 0xFD0,
    "combat/hit.part": 0x148,
}


class HitShapesSigdbTest(unittest.TestCase):
    exes = []

    def test_resolution(self):
        self.assertTrue(self.exes, "no executable given")
        for side, path in self.exes:
            sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
            record_path = ROOT / "sigdb" / "builds" / side / f"{sha}.json"
            self.assertTrue(record_path.exists(), f"{path}: no {side} build record for {sha}")
            record = json.loads(record_path.read_text())
            build = record["steam_build"]
            doc = merged(ROOT / "sigdb" / "symbols" / f"{side}.json")
            symbols, constants, features = Resolver(Image(path), doc).run()
            with self.subTest(side=side, build=build):
                feature = doc["features"][FEATURE]
                self.assertEqual(sorted(feature["constants"]), sorted(OFFSETS))
                lost = {n: symbols.get(n) for n in feature["symbols"] if not symbols.get(n, {}).get("ok")}
                lost |= {n: constants.get(n) for n in feature["constants"] if not constants.get(n, {}).get("ok")}
                on = bool(features.get(FEATURE))
                self.assertEqual(on, not lost, f"{build}: {lost}")
                if FEATURE in record["features"] or build == NEWEST[side]:
                    self.assertEqual(bool(record["features"].get(FEATURE)), on, f"{build}: the build record")
                got = {n: constants[n]["value"] for n in OFFSETS if constants.get(n, {}).get("ok")}
                differ = {n: hex(v) for n, v in got.items() if v != OFFSETS[n]}
                if build == NEWEST[side]:
                    self.assertTrue(on, f"{build}: {lost}")
                    self.assertEqual(differ, {}, f"{build}: offsets that are not the ones read")
                    self.assertIn(HOOK, feature["symbols"])
                print(f"RESOLVED {side} {build}: {FEATURE} {'on' if on else f'OFF ({sorted(lost)})'}"
                      f"{f', differs: {differ}' if differ else ''}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for name in ("server", "client"):
        parser.add_argument(f"--{name}", action="append", default=[], help=f"a {name} executable copy (repeat)")
    given = parser.parse_args()
    HitShapesSigdbTest.exes = [(side, path) for side in ("server", "client") for path in getattr(given, side)]
    unittest.main(argv=[sys.argv[0]], verbosity=2)
