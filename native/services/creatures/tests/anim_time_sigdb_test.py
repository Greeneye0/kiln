#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Where in its clip a creature is (sigdb creatures.animation_time, since mod API 0.2.80 (0.2.0-dev.33.37)) on explicit, read-only executable copies.

    python3 -I native/services/creatures/tests/anim_time_sigdb_test.py --exe <enshrouded_server.exe> --exe <enshrouded.exe> ...

Each copy must be one of the builds with a build record. Checked, with the side's whole composed sigdb:
- on the newest builds (NEWEST) the feature is on and every offset is the one read in docs/re/animation-graph-time.md;
- on every other given build it is wholly on or wholly off (an off build answers "unavailable" with its reason), and what
  differs from the newest builds is printed;
- the build record says what the resolve says;
- a lost probe of this feature holds creatures.animation_time and nothing else, and the lookup it shares with
  creatures.hit_shapes holds exactly those two.
No executable is launched or modified.
"""
import argparse
import copy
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

FEATURE = "creatures.animation_time"
SHARED = "@anim/LookupSlots"  # hit-shapes.json's: creatures.hit_shapes reads the same pool
NEWEST = {"client": 27410447, "server": 27410843}
OFFSETS = {
    "anim/node.type": 4, "anim/node.stamp": 4, "anim/blend.share": 0x8, "anim/clip.time": 0x18, "anim/clipdef.duration": 0xC,
    "anim/clipdef.loop": 0x8, "anim/clipdef.loop_mode": 0x8E, "anim/graph.root": 0x88, "anim/graph.nodes": 0x9C,
    "anim/graph.node_count": 0xA0, "anim/machine.current": 0x8, "anim/machine.transitions": 0xC,
    "anim/transition.count": 8, "anim/transition.stride": 0x28, "anim/transition.order": 0x25,
    "anim/select.value": 0x8, "anim/select.inputs": 0xC, "anim/instance.nodes": 0x4B0, "anim/instance.states": 0x10,
    "anim/instance.updates": 0x420, "anim/instance.force_loop": 0xFC6, "anim/nodeval.def": 0x8,
    "anim/nodeval.state": 0xC, "anim/map.count": 0x54, "anim/map.cap": 0x10, "anim/map.bits": 0x8,
    "anim/map.keys": 0x28, "anim/map.values": 0x40, "anim/blend.lower": 0x18, "anim/blend.upper": 0x1C,
    "anim/blend.weight": 0x10, "anim/sys.generations": 0x50, "anim/sys.instances": 0x38, "anim/instance.stride": 0xFD0,
}
NEVER = "DE AD BE EF 11 22 33 44 55 66 77 88"


def side_of(path):
    return "server" if Path(path).name.lower() == "enshrouded_server.exe" else "client"


class AnimTimeSigdbTest(unittest.TestCase):
    exes = []

    @classmethod
    def setUpClass(cls):
        cls.builds = []
        for path in cls.exes:
            side = side_of(path)
            sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
            record_path = ROOT / "sigdb" / "builds" / side / f"{sha}.json"
            if not record_path.exists():
                raise AssertionError(f"{path}: no {side} build record for {sha}")
            record = json.loads(record_path.read_text())
            image = Image(path)
            doc = merged(ROOT / "sigdb" / "symbols" / f"{side}.json")
            cls.builds.append((side, record["steam_build"], image, doc, record, Resolver(image, doc).run()))

    def test_definitions(self):
        doc = merged(ROOT / "sigdb" / "symbols" / "server.json")
        feature = doc["features"][FEATURE]
        self.assertEqual(sorted(feature["constants"]), sorted(OFFSETS))
        own = set(feature["symbols"]) - {SHARED}
        self.assertIn(SHARED, feature["symbols"])
        for name, other in doc["features"].items():
            if name != FEATURE:
                self.assertFalse(set(other.get("symbols", [])) & own, f"{name} lists an input of {FEATURE}")

    def test_resolution(self):
        self.assertTrue(self.builds, "no executable given")
        for side, build, image, doc, record, (symbols, constants, features) in self.builds:
            with self.subTest(side=side, build=build):
                feature = doc["features"][FEATURE]
                lost = {n: symbols.get(n) for n in feature["symbols"] if not symbols.get(n, {}).get("ok")}
                lost |= {n: constants.get(n) for n in feature["constants"] if not constants.get(n, {}).get("ok")}
                on = bool(features.get(FEATURE))
                self.assertEqual(on, not lost, f"{build}: {lost}")
                got = {n: constants[n]["value"] for n in OFFSETS if constants.get(n, {}).get("ok")}
                differ = {n: hex(v) for n, v in got.items() if v != OFFSETS[n]}
                if build == NEWEST[side]:
                    self.assertTrue(on, f"{build}: {lost}")
                    self.assertEqual(differ, {}, f"{build}: offsets that are not the ones read")
                    self.assertTrue(record["features"].get(FEATURE), f"{build}: the build record")
                    for name, value in got.items():
                        self.assertEqual(record["constants"].get(name), hex(value), f"{build}: record {name}")
                state = "on" if on else f"OFF ({sorted(lost)})"
                print(f"RESOLVED {side} {build}: {FEATURE} {state}{f', differs: {differ}' if differ else ''}", flush=True)

    def test_a_lost_probe_holds_only_its_features(self):
        self.assertTrue(self.builds, "no executable given")
        for side, build, image, doc, _, (_, _, features) in self.builds:
            if build != NEWEST[side]:
                continue
            for probe in doc["features"][FEATURE]["symbols"]:
                with self.subTest(build=build, probe=probe):
                    changed = copy.deepcopy(doc)
                    changed["symbols"][probe]["find"] = [{"pattern": NEVER}]
                    _, _, held = Resolver(image, changed).run()
                    self.assertFalse(held.get(FEATURE), f"{build}: lost {probe} must hold {FEATURE}")
                    allowed = {FEATURE, "creatures.hit_shapes"} if probe == SHARED else {FEATURE}
                    moved = sorted(n for n in features if n not in allowed and bool(held.get(n)) != bool(features[n]))
                    self.assertEqual(moved, [], f"{build}: lost {probe} changed other features")
            print(f"SCOPED {side} {build}: a lost probe holds {FEATURE} alone", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--exe", action="append", required=True, help="an executable copy (repeat)")
    AnimTimeSigdbTest.exes = parser.parse_args().exe
    unittest.main(argv=[sys.argv[0]], verbosity=2)
